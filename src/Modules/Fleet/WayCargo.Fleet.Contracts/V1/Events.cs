using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Fleet.Contracts.V1;

public sealed record VehicleRevised(Guid VehicleId, Guid DriverId) : IIntegrationEventPayload;

public static class FleetEventTypes
{
    public const string Revised = "vehicle.revised.v1";
}
