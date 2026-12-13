using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Trips.Contracts.V1;

public sealed record TripChanged(Guid TripId, Guid VehicleId, Guid DriverId, TripState State, long PlanVersion)
    : IIntegrationEventPayload;

public static class TripsEventTypes
{
    public const string Planned = "trip.planned.v1";
    public const string PlanChanged = "trip.plan-changed.v1";
    public const string SearchRadiusChanged = "trip.search-radius-changed.v1";
    public const string Activated = "trip.activated.v1";
    public const string Completed = "trip.completed.v1";
    public const string Cancelled = "trip.cancelled.v1";
}
