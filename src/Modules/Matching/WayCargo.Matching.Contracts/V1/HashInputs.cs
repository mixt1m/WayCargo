using System.Collections.Immutable;
using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Contracts.V1;

// The property order in these records is part of the v1 hash format.
public sealed record TermsHashInput(
    Guid CargoId,
    Guid TripId,
    Guid VehicleId,
    Guid DriverId,
    Guid ShipperId,
    Money Price,
    Window Pickup,
    Window Delivery,
    ImmutableArray<Piece> Pieces,
    decimal TotalMassKg,
    decimal TotalVolumeM3,
    ImmutableArray<PromisedStop> Stops,
    TripLimits TripLimits,
    VehicleLimits VehicleLimits,
    long AdditionalMeters,
    long AdditionalDrivingSeconds,
    long AdditionalTotalSeconds,
    Economics Economics,
    ImmutableArray<string> Warnings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FinishChange? FinishChange = null)
{
    public static TermsHashInput Create(RecommendationSnapshot recommendation, CargoSnapshot cargo,
        TripSnapshot trip, VehicleSpecSnapshot vehicle, ImmutableArray<Guid> newStopIds)
    {
        OfferTerms terms = recommendation.Terms;
        ImmutableArray<Piece> pieces = cargo.Pieces
            .OrderBy(static piece => piece.Id.ToString("D"), StringComparer.Ordinal)
            .Select(static piece => piece with
            {
                AllowedOrientations = piece.AllowedOrientations.Distinct()
                    .OrderBy(static orientation => orientation.ToString(), StringComparer.Ordinal)
                    .ToImmutableArray(),
                Tags = HashSets.Ordinal(piece.Tags),
                IncompatibleTags = HashSets.Ordinal(piece.IncompatibleTags)
            }).ToImmutableArray();

        return new(terms.CargoId, terms.TripId, terms.VehicleId, terms.DriverId, terms.ShipperId, terms.Price,
            terms.Pickup, terms.Delivery, pieces, cargo.TotalMassKg, cargo.TotalVolumeM3,
            HashStops.Create(recommendation.ProposedRoute.Stops, newStopIds)
                .Select(static stop => stop.Estimate with
                {
                    Arrival = TruncateToSecond(stop.Estimate.Arrival),
                    Departure = TruncateToSecond(stop.Estimate.Departure)
                }).ToImmutableArray(),
            new(trip.LatestEnd, trip.Unavailable.Distinct().OrderBy(static window => window.Start)
                .ThenBy(static window => window.End).ToImmutableArray(),
                trip.MaxExtraMeters, trip.MaxExtraSeconds, trip.FrozenHorizonSeconds),
            new(vehicle.BodyKind, vehicle.Interior, vehicle.Door, vehicle.MaxPayloadKg, vehicle.MaxGrossKg,
                vehicle.Exterior, vehicle.TareKg, vehicle.Supports, vehicle.OperatingRange, HashSets.Ordinal(vehicle.Tags)),
            recommendation.AdditionalMeters, recommendation.AdditionalDrivingSeconds,
            recommendation.AdditionalTotalSeconds,
            recommendation.Economics with
            {
                MissingCosts = HashSets.Ordinal(recommendation.Economics.MissingCosts),
                Details = null,
                AfterKnownCosts = null
            },
            HashSets.Ordinal(recommendation.Warnings), recommendation.FinishChange);
    }

    private static DateTimeOffset TruncateToSecond(DateTimeOffset value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerSecond));
}

public sealed record PromisedStop(
    Guid StopId,
    StopKind Kind,
    Guid? CargoId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OrderId,
    Point Location,
    Window Window,
    long ServiceSeconds,
    DateTimeOffset Arrival,
    DateTimeOffset Departure);

public sealed record TripLimits(
    DateTimeOffset LatestEnd,
    ImmutableArray<Window> Unavailable,
    long MaxExtraMeters,
    long MaxExtraSeconds,
    long FrozenHorizonSeconds);

public sealed record VehicleLimits(
    string BodyKind,
    SizeMm? Interior,
    RearDoor? Door,
    decimal MaxPayloadKg,
    decimal MaxGrossKg,
    SizeMm? Exterior,
    decimal? TareKg,
    ImmutableArray<Support> Supports,
    Temperature? OperatingRange,
    ImmutableArray<string> Tags);

public sealed record PlanHashInput(
    Inputs Inputs,
    long RouteVersion,
    ImmutableArray<PlanStop> Stops,
    RouteResult Route,
    ImmutableArray<LegCapacity> Capacity,
    PackingPlan Packing)
{
    public static PlanHashInput Create(Inputs inputs, RoutePlanSnapshot route, PackingPlan packing,
        ImmutableArray<Guid> newStopIds)
    {
        return new(inputs, route.Version, HashStops.Create(route.Stops, newStopIds),
            route.Route with { Warnings = HashSets.Ordinal(route.Route.Warnings) }, route.Capacity, packing);
    }
}

public sealed record PlanStop(PromisedStop Estimate, StopState State, DateTimeOffset? ActualAt);

internal static class HashStops
{
    internal static ImmutableArray<PlanStop> Create(
        ImmutableArray<TimedStop> stops, ImmutableArray<Guid> newStopIds)
    {
        var ids = newStopIds.ToImmutableHashSet();
        return stops.Select(timed =>
        {
            Stop stop = timed.Stop;
            PromisedStop estimate = new(stop.Id, stop.Kind, stop.CargoId,
                ids.Contains(stop.Id) ? null : stop.OrderId, stop.Visit.Place.Location, stop.Visit.Window,
                stop.Visit.ServiceSeconds, timed.Arrival, timed.Departure);
            return new PlanStop(estimate, stop.State, stop.ActualAt);
        }).ToImmutableArray();
    }
}

internal static class HashSets
{
    internal static ImmutableArray<string> Ordinal(ImmutableArray<string> values) =>
        values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
}
