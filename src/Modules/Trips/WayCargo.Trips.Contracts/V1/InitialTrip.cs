using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Packing.Contracts.V1;

namespace WayCargo.Trips.Contracts.V1;

public sealed record TripAvailability(bool VehicleBusy, bool DriverBusy);

public interface ITripAvailabilityReader
{
    Task<TripAvailability> GetAsync(Guid driverId, Guid vehicleId, Window interval, CancellationToken ct);
}

public interface IInitialTripPlanner
{
    Task<RoutePlanSnapshot> BuildAsync(VehicleSpecSnapshot vehicle, CargoSnapshot cargo,
        ImmutableArray<Stop> stops, Window interval, ImmutableArray<Window> unavailable, CancellationToken ct);
}

public sealed record InitialTripAssignment(Guid TripId, Guid OrderId, Guid DriverId, Guid VehicleId,
    long VehicleVersion, Place Origin, DateTimeOffset Departure, DateTimeOffset LatestEnd,
    ImmutableArray<Window> Unavailable, CostProfile? Costs, RoutePlanSnapshot Route, PackingPlan Packing,
    TripSearchSettings? SearchSettings = null);

public interface IInitialTripPort
{
    // Both operations join the caller's transaction. Orders holds Fleet and Cargo first.
    Task CreateAsync(InitialTripAssignment assignment, CargoSnapshot cargo, CancellationToken ct);
    Task CancelAsync(Guid tripId, long expectedVersion, Guid orderId, CancellationToken ct);
}
