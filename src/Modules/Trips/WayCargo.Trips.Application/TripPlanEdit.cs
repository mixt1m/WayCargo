using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Application;

internal static class TripPlanEdit
{
    public static ImmutableArray<Stop> Stops(Trip current, Trip edited)
    {
        var existing = current.Plan!.Stops.Select(item => item.Stop).ToImmutableArray();
        var byId = existing.ToDictionary(stop => stop.Id);
        var retained = edited.Input.Stops.Select(stop => stop.Id!.Value).ToHashSet();
        var end = existing[^1].Id;
        var finalDelivery = !current.HasMovedFinish && current.GetFlexibleFinish() is null &&
            existing[^2] is { Kind: StopKind.Delivery, OrderId: not null } delivery &&
            delivery.OrderId == current.PrimaryOrderId ? delivery : null;
        var ordersAfter = new Dictionary<Guid, List<Stop>>();
        var anchor = existing[0].Id;
        foreach (var stop in existing)
        {
            if (retained.Contains(stop.Id))
            {
                anchor = stop.Id;
            }
            else if (stop.OrderId.HasValue && stop != finalDelivery)
            {
                if (!ordersAfter.TryGetValue(anchor, out var orders))
                {
                    orders = [];
                    ordersAfter.Add(anchor, orders);
                }
                orders.Add(stop);
            }
        }

        var result = ImmutableArray.CreateBuilder<Stop>();
        foreach (var stop in edited.Input.Stops)
        {
            var id = stop.Id!.Value;
            if (id == end && finalDelivery is not null)
                result.Add(finalDelivery);
            result.Add(byId.TryGetValue(id, out var old)
                ? old with
                {
                    Kind = stop.Kind,
                    Visit = id == end && current.HasMovedFinish
                        ? stop.Visit with { Place = old.Visit.Place } : stop.Visit
                }
                : new(id, stop.Kind, StopState.Pending, null, null, stop.Visit, null));
            if (ordersAfter.TryGetValue(id, out var orders))
                result.AddRange(orders);
        }

        var proposed = result.ToImmutable();
        current.Require(proposed.Length <= 50 && proposed.Where(stop => stop.OrderId.HasValue)
            .SequenceEqual(existing.Where(stop => stop.OrderId.HasValue)));
        return proposed;
    }

    public static int ProtectedPrefix(Trip current, Trip edited, DateTimeOffset now)
    {
        var horizon = Math.Max(current.Input.FrozenHorizonSeconds, edited.Input.FrozenHorizonSeconds);
        var cutoff = now > DateTimeOffset.MaxValue.AddSeconds(-horizon) ? DateTimeOffset.MaxValue : now.AddSeconds(horizon);
        var prefix = current.Plan!.Stops.TakeWhile(item => item.Stop.State != StopState.Pending ||
            item.Arrival <= cutoff).Count();
        var preserveUntil = prefix > 0 && current.Plan.Stops[prefix - 1].Departure > cutoff
            ? current.Plan.Stops[prefix - 1].Departure : cutoff;
        current.Require(edited.Input.Unavailable.Select(window => Clip(window, preserveUntil))
            .OfType<Window>().SequenceEqual(current.Input.Unavailable.Select(window => Clip(window, preserveUntil))
                .OfType<Window>()));
        return prefix;
    }

    private static Window? Clip(Window window, DateTimeOffset until) =>
        window.Start >= until ? null : window with { End = window.End < until ? window.End : until };
}
