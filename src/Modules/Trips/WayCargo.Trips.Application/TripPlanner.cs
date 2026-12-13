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
    public async Task<RoutePlanSnapshot> BuildAsync(VehicleSpecSnapshot vehicle, CargoSnapshot cargo,
        ImmutableArray<Stop> stops, Window interval, ImmutableArray<Window> unavailable, CancellationToken ct)
    {
        var points = stops.Select(stop => stop.Visit.Place.Location).ToImmutableArray();
        var roadStops = points.Where((point, index) => index == 0 || point != points[index - 1]).ToImmutableArray();
        // Keep the logical stops and insert zero-length legs for adjacent stops at the same point.
        var road = roadStops.Length == 1
            ? new RouteResult([], [], new(0, 0), Territory.Unknown, false, false, null, "stationary-v1", null, [])
            : await routing.RouteAsync(new(roadStops, Profile(vehicle)), ct);
        if (road.Legs.IsDefault || road.Lines.IsDefault || road.Legs.Length != roadStops.Length - 1 ||
            road.Lines.Length != road.Legs.Length)
            throw new ContractFailure(ErrorCodes.InvalidProviderResponse);
        if (road.Territory == Territory.ForeignDetected) throw new ContractFailure(ErrorCodes.NoRoute);

        var legs = ImmutableArray.CreateBuilder<Leg>(points.Length - 1);
        var lines = ImmutableArray.CreateBuilder<ImmutableArray<Point>>(points.Length - 1);
        for (int i = 1, roadIndex = 0; i < points.Length; i++)
        {
            if (points[i] == points[i - 1])
            {
                legs.Add(new(0, 0));
                lines.Add([points[i], points[i]]);
            }
            else
            {
                legs.Add(road.Legs[roadIndex]);
                lines.Add(road.Lines[roadIndex++]);
            }
        }

        var route = road with { Legs = legs.MoveToImmutable(), Lines = lines.MoveToImmutable() };
        var plan = TripSchedule.Build(1, stops, route, interval.Start, interval.End, unavailable, []);
        // Provider totals and legs round independently. Use the same leg durations as the schedule.
        return plan with
        {
            Route = route with { Total = new(route.Legs.Sum(leg => leg.DistanceMeters), route.Legs.Sum(leg => leg.DrivingSeconds)) },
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

        var route = await routing.RouteAsync(new([.. remaining.Select(stop => stop.Visit.Place.Location)],
            Profile(vehicle)), ct);
        var version = NextPlanVersion(old);
        var schedule = TripSchedule.Build(version, remaining, route,
            useBase ? operationalBase!.At : trip.Input.Departure, trip.Input.LatestEnd, trip.Input.Unavailable, []);
        if (useBase && completed == 0)
        {
            // The unreached Start anchors the approach from the confirmed position.
            schedule = schedule with
            {
                Stops = schedule.Stops.RemoveAt(0),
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
            var prefixLegs = old!.Route.Legs.Take(completed - 1);
            var legs = prefixLegs.Concat(route.Legs).ToImmutableArray();
            var territory = old.Route.Territory == Territory.ForeignDetected || route.Territory == Territory.ForeignDetected
                ? Territory.ForeignDetected : old.Route.Territory == Territory.DomesticConfirmed &&
                  route.Territory == Territory.DomesticConfirmed ? Territory.DomesticConfirmed : Territory.Unknown;
            schedule = schedule with
            {
                Stops = [.. old.Stops.Take(completed), .. schedule.Stops.Skip(1)],
                Route = route with
                {
                    Legs = legs,
                    Lines = [.. old.Route.Lines.Take(completed - 1), .. route.Lines],
                    Total = new(legs.Sum(leg => leg.DistanceMeters), legs.Sum(leg => leg.DrivingSeconds)),
                    Territory = territory,
                    HasFerry = Combine(old.Route.HasFerry, route.HasFerry),
                    HasToll = Combine(old.Route.HasToll, route.HasToll),
                    KnownTollCost = null,
                    Warnings = [.. old.Route.Warnings.Concat(route.Warnings).Distinct(StringComparer.Ordinal)]
                }
            };
        }

        return schedule;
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
