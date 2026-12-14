using System.Collections.Immutable;
using System.Globalization;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Application;

public sealed class TripPlanner(IRoutingProvider routing) : IInitialTripPlanner
{
    internal async Task<RoutePlanSnapshot> EditActiveAsync(Trip trip, VehicleSpecSnapshot vehicle,
        ImmutableArray<Stop> stops, int prefix, DateTimeOffset now, CancellationToken ct)
    {
        var old = trip.Plan!;
        trip.Require(prefix < stops.Length && stops.Take(prefix).SequenceEqual(old.Stops.Take(prefix).Select(item => item.Stop)));
        if (prefix == 0)
        {
            var planned = await BuildAsync(trip, vehicle, stops, ct);
            trip.Require(planned.Stops[0].Arrival >= now);
            return planned;
        }

        var anchor = old.Stops[prefix - 1];
        var start = anchor.Stop.ActualAt ?? anchor.Departure;
        var location = anchor.Stop.Visit.Place.Location;
        if (anchor.Stop.State == StopState.Completed && trip.Base is { } operationalBase && operationalBase.At >= start)
        {
            start = operationalBase.At;
            location = operationalBase.Location;
        }
        if (start < now) start = now;
        trip.Require(start < trip.Input.LatestEnd);
        var origin = new Stop(Guid.Empty, StopKind.Start, StopState.Pending, null, null,
            new(anchor.Stop.Visit.Place with { Location = location }, new(start, trip.Input.LatestEnd), 0), null);
        var remaining = stops.Skip(prefix).Prepend(origin).ToImmutableArray();
        var route = await routing.RouteLogicalStopsAsync(new([.. remaining.Select(stop => stop.Visit.Place.Location)],
            Profile(vehicle)), ct);
        var schedule = TripSchedule.Build(NextPlanVersion(old), remaining, route, start, trip.Input.LatestEnd,
            trip.Input.Unavailable, []);
        return JoinPrefix(old, route, schedule, prefix);
    }

    public async Task<RoutePlanSnapshot> BuildAsync(VehicleSpecSnapshot vehicle, CargoSnapshot cargo,
        ImmutableArray<Stop> stops, Window interval, ImmutableArray<Window> unavailable, CancellationToken ct)
    {
        var route = await routing.RouteLogicalStopsAsync(new([.. stops.Select(stop => stop.Visit.Place.Location)],
            Profile(vehicle)), ct);
        if (route.Territory == Territory.ForeignDetected) throw new ContractFailure(ErrorCodes.NoRoute);
        var plan = TripSchedule.Build(1, stops, route, interval.Start, interval.End, unavailable, []);
        // Provider totals and legs round independently. Use the same leg durations as the schedule.
        return plan with
        {
            Route = route with { Total = new(route.Legs.Sum(leg => leg.DistanceMeters), route.Legs.Sum(leg => leg.DrivingSeconds)) },
            Metrics = plan.Metrics! with { DistanceMeters = route.Legs.Sum(leg => leg.DistanceMeters) },
            Capacity = Capacity(plan, vehicle, new Dictionary<Guid, CargoSnapshot> { [cargo.Id] = cargo })
        };
    }

    public async Task<RoutePlanSnapshot> BuildAsync(Trip trip, VehicleSpecSnapshot vehicle,
        ImmutableArray<Stop> stops, CancellationToken ct)
    {
        var old = trip.Plan;
        var completed = stops.TakeWhile(stop => stop.State == StopState.Completed).Count();
        var remaining = stops.Skip(completed).ToImmutableArray();
        if (remaining.IsEmpty)
        {
            throw new ContractFailure(ErrorCodes.StateConflict, trip.Id);
        }

        var operationalBase = trip.Base;
        bool useBase = trip.State == TripState.Active && operationalBase is not null;
        if (useBase)
        {
            var origin = new Stop(Guid.Empty, StopKind.Start, StopState.Pending, null, null,
                stops[0].Visit with
                {
                    Place = stops[0].Visit.Place with { Location = operationalBase!.Location },
                    Window = new(operationalBase.At, trip.Input.LatestEnd),
                    ServiceSeconds = 0
                }, null);
            remaining = remaining.Insert(0, origin);
        }

        RouteRequest request = new([.. remaining.Select(stop => stop.Visit.Place.Location)], Profile(vehicle));
        var route = trip.PrimaryOrderId.HasValue || trip.HasMovedFinish || trip.HasOriginalFinishStop
            ? await routing.RouteLogicalStopsAsync(request, ct)
            : await routing.RouteAsync(request, ct);
        var version = NextPlanVersion(old);
        var schedule = TripSchedule.Build(version, remaining, route,
            useBase ? operationalBase!.At : trip.Input.Departure, trip.Input.LatestEnd, trip.Input.Unavailable, []);
        if (useBase && completed == 0)
        {
            // The unreached Start anchors the approach from the confirmed position.
            schedule = schedule with
            {
                Stops = schedule.Stops.RemoveAt(0),
                Metrics = schedule.Metrics! with { IsRemaining = true },
                Route = route with
                {
                    Legs = route.Legs.RemoveAt(0), Lines = route.Lines.RemoveAt(0),
                    Total = new(route.Legs.Skip(1).Sum(leg => leg.DistanceMeters),
                        route.Legs.Skip(1).Sum(leg => leg.DrivingSeconds)),
                    KnownTollCost = null
                }
            };
        }
        else if (completed > 0)
        {
            schedule = JoinPrefix(old!, route, schedule, completed);
        }

        return schedule;
    }

    private static RoutePlanSnapshot JoinPrefix(RoutePlanSnapshot old, RouteResult route,
        RoutePlanSnapshot schedule, int count)
    {
        var legs = old.Route.Legs.Take(count - 1).Concat(route.Legs).ToImmutableArray();
        var territory = old.Route.Territory == Territory.ForeignDetected || route.Territory == Territory.ForeignDetected
            ? Territory.ForeignDetected : old.Route.Territory == Territory.DomesticConfirmed &&
              route.Territory == Territory.DomesticConfirmed ? Territory.DomesticConfirmed : Territory.Unknown;
        return schedule with
        {
            Stops = [.. old.Stops.Take(count), .. schedule.Stops.Skip(1)],
            Metrics = schedule.Metrics! with { IsRemaining = true },
            Route = route with
            {
                Legs = legs,
                Lines = [.. old.Route.Lines.Take(count - 1), .. route.Lines],
                Total = new(legs.Sum(leg => leg.DistanceMeters), legs.Sum(leg => leg.DrivingSeconds)),
                Territory = territory,
                HasFerry = Combine(old.Route.HasFerry, route.HasFerry),
                HasToll = Combine(old.Route.HasToll, route.HasToll),
                KnownTollCost = null,
                Warnings = [.. old.Route.Warnings.Concat(route.Warnings).Distinct(StringComparer.Ordinal)]
            }
        };
    }

    public static ImmutableArray<LegCapacity> Capacity(RoutePlanSnapshot plan, VehicleSpecSnapshot vehicle,
        ImmutableArray<Commitment> commitments) =>
        Capacity(plan, vehicle, commitments.ToDictionary(item => item.Cargo.Id, item => item.Cargo));

    private static ImmutableArray<LegCapacity> Capacity(RoutePlanSnapshot plan, VehicleSpecSnapshot vehicle,
        Dictionary<Guid, CargoSnapshot> cargoById)
    {
        decimal remainingKg = vehicle.MaxPayloadKg;
        decimal remainingM3 = TripSchedule.BodyVolume(vehicle);
        var result = ImmutableArray.CreateBuilder<LegCapacity>(plan.Stops.Length - 1);
        for (int i = 0; i < plan.Stops.Length - 1; i++)
        {
            var stop = plan.Stops[i].Stop;
            if (stop.CargoId is { } id && cargoById.TryGetValue(id, out var cargo))
            {
                var sign = stop.Kind == StopKind.Pickup ? -1 : 1;
                remainingKg += sign * cargo.TotalMassKg;
                remainingM3 += sign * cargo.TotalVolumeM3;
            }

            if (remainingKg < 0 || remainingM3 < 0)
            {
                throw new ContractFailure(ErrorCodes.ProvenInfeasible);
            }

            result.Add(new(stop.Id, plan.Stops[i + 1].Stop.Id, remainingKg, remainingM3));
        }

        return result.MoveToImmutable();
    }

    public static long NextPlanVersion(RoutePlanSnapshot? current) => current?.Version == long.MaxValue
        ? throw new ContractFailure(ErrorCodes.StateConflict)
        : (current?.Version ?? 0) + 1;

    public static TruckProfile Profile(VehicleSpecSnapshot vehicle) =>
        new(vehicle.Exterior, vehicle.MaxGrossKg, vehicle.Version.ToString(CultureInfo.InvariantCulture));

    private static bool? Combine(bool? first, bool? second) =>
        first == true || second == true ? true : first == false && second == false ? false : null;
}
