using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;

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
