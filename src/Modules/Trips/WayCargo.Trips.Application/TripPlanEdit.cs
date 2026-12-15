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
        var endVisit = existing[^1].Visit;
        if (endVisit.Window.End == current.Input.LatestEnd)
            endVisit = endVisit with { Window = endVisit.Window with { End = edited.Input.LatestEnd } };
        var finalDelivery = !current.HasMovedFinish && current.GetFlexibleFinish() is null &&
            existing[^2] is { Kind: StopKind.Delivery, OrderId: not null } delivery &&
            delivery.OrderId == current.PrimaryOrderId ? delivery : null;
        var stopsAfter = new Dictionary<Guid, List<Stop>>();
        var anchor = existing[0].Id;
        foreach (var stop in existing)
        {
            if (retained.Contains(stop.Id))
            {
                anchor = stop.Id;
            }
            else if (stop.Id == current.Id || stop.OrderId.HasValue && stop != finalDelivery)
            {
                if (!stopsAfter.TryGetValue(anchor, out var following))
                {
                    following = [];
                    stopsAfter.Add(anchor, following);
                }
                following.Add(stop);
            }
        }

        var result = ImmutableArray.CreateBuilder<Stop>();
        foreach (var stop in edited.Input.Stops)
        {
            var id = stop.Id!.Value;
            if (id == end && finalDelivery is not null)
                result.Add(finalDelivery);
            var visit = stop.Visit;
            if (id == end && (current.HasMovedFinish || current.HasOriginalFinishStop))
                visit = current.PrimaryOrderId.HasValue ? visit with { Place = endVisit.Place } : endVisit;
            result.Add(byId.TryGetValue(id, out var old) ? old with { Kind = stop.Kind, Visit = visit } :
                new(id, stop.Kind, StopState.Pending, null, null, visit, null));
            if (stopsAfter.TryGetValue(id, out var following))
                result.AddRange(following);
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
