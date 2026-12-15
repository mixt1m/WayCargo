using System.Collections.Immutable;
using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Trips.Contracts.V1;

public enum TripState
{
    Draft,
    Planned,
    Active,
    Completed,
    Cancelled
}

public enum StopKind
{
    Start,
    Pickup,
    Delivery,
    Break,
    Waypoint,
    End
}

public enum StopState
{
    Pending,
    Arrived,
    Completed,
    Skipped
}

public sealed record Stop(Guid Id, StopKind Kind, StopState State, Guid? CargoId, Guid? OrderId,
    Visit Visit, DateTimeOffset? ActualAt);

public sealed record TimedStop(Stop Stop, DateTimeOffset Arrival, DateTimeOffset Departure,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StopTiming? Timing = null);

public sealed record StopTiming(DateTimeOffset ServiceStart, DateTimeOffset ServiceEnd,
    long WindowWaitSeconds, long SlotWaitSeconds, long ServiceSeconds)
{
    public long WaitingSeconds => WindowWaitSeconds + SlotWaitSeconds;
}

public sealed record TripTime(long DrivingSeconds, long WaitingSeconds, long ServiceSeconds, long OtherSeconds)
{
    public long TotalSeconds => DrivingSeconds + WaitingSeconds + ServiceSeconds + OtherSeconds;

    public TripTime ChangeFrom(TripTime baseline) => new(DrivingSeconds - baseline.DrivingSeconds,
        WaitingSeconds - baseline.WaitingSeconds, ServiceSeconds - baseline.ServiceSeconds, OtherSeconds - baseline.OtherSeconds);
}

public sealed record PlanMetrics(DateTimeOffset From, bool IsRemaining, long DistanceMeters, TripTime Time, Money? Toll);

public sealed record LegCapacity(Guid FromStopId, Guid ToStopId, decimal RemainingKg,
    decimal RemainingM3);

public sealed record RoutePlanSnapshot(long Version, ImmutableArray<TimedStop> Stops,
    RouteResult Route, ImmutableArray<LegCapacity> Capacity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanMetrics? Metrics = null);

public sealed record CostProfile(decimal? LitersPer100Km, decimal? RubPerLiter,
    decimal? OperatingRubPerKm, decimal? DrivingRubPerHour, decimal? ServiceWaitRubPerHour);

public static class TripSearchRadius
{
    public const int MinimumKm = 1;
    public const int MaximumKm = 500;
    public const int DefaultKm = 25;
    public const int MetersPerKm = 1000;
}

public sealed record TripSnapshot(Guid Id, long Version, Guid DriverId, Guid VehicleId,
    TripState State, Point OriginForCalculation, DateTimeOffset StartForCalculation,
    DateTimeOffset LatestEnd, ImmutableArray<Window> Unavailable, long MaxExtraMeters,
    long MaxExtraSeconds, long FrozenHorizonSeconds, CostProfile Costs,
    RoutePlanSnapshot CurrentRoute, PackingPlan? CurrentPacking,
    ImmutableArray<CargoSnapshot> Commitments, ImmutableArray<Placement> Onboard,
    int SearchRadiusMeters = TripSearchRadius.DefaultKm * TripSearchRadius.MetersPerKm,
    Guid? PrimaryOrderId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FlexibleFinish? FlexibleFinish = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Stop? OriginalFinish = null)
{
    public bool RequiresOriginalFinish(Point finish) => OriginalFinish is { } original &&
        (finish != original.Visit.Place.Location ||
            CurrentRoute.Stops[^1].Stop.Visit.Place.Location != original.Visit.Place.Location ||
            CurrentRoute.Stops.Any(item => item.Stop.Id == original.Id));

    public bool PreservesOriginalFinish(RoutePlanSnapshot proposal)
    {
        if (OriginalFinish is not { } original) return true;
        if (proposal.Stops.IsDefaultOrEmpty) return false;
        if (!RequiresOriginalFinish(proposal.Stops[^1].Stop.Visit.Place.Location)) return true;
        var existing = CurrentRoute.Stops.FirstOrDefault(item => item.Stop.Id == original.Id);
        return proposal.Stops.Count(item => item.Stop == (existing?.Stop ?? original)) == 1;
    }
}

public interface ITripSnapshotReader
{
    Task<TripSnapshot?> GetAsync(Guid tripId, ReadMode mode, CancellationToken ct);
    Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct);
}

public sealed record TripChange(Guid TripId, long ExpectedVersion, Guid OrderId, Guid CargoId,
    long VehicleVersion, RoutePlanSnapshot NextRoute, PackingPlan NextPacking, string PlanHash);

public interface ITripPlanPort
{
    Task ApplyAssignmentAsync(TripChange change, CargoSnapshot assignedCargo, CancellationToken ct);
    Task RemoveAssignmentAsync(TripChange change, CancellationToken ct);
}

public interface ITripOrderLifecyclePort
{
    Task CompleteStopAsync(Guid tripId, long expectedVersion, Guid orderId, Guid stopId,
        StopKind kind, DateTimeOffset occurredAt, CancellationToken ct);
}

public sealed record RemainingPlan(RoutePlanSnapshot Route, PackingPlan Packing, string PlanHash);

public interface ITripReplanner
{
    Task<RemainingPlan> WithoutOrderAsync(TripSnapshot trip, VehicleSpecSnapshot vehicle,
        Guid orderId, CancellationToken ct);
}
