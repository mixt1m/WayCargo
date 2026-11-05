using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Cargo.Contracts.V1;

public sealed record CargoChanged(Guid CargoId, Guid ShipperId, CargoState State, Guid? OrderId = null)
    : IIntegrationEventPayload;

public static class CargoEventTypes
{
    public const string Published = "cargo.published.v1";
    public const string Revised = "cargo.revised.v1";
    public const string Assigned = "cargo.assigned.v1";
    public const string Republished = "cargo.republished.v1";
    public const string Completed = "cargo.completed.v1";
    public const string Cancelled = "cargo.cancelled.v1";
    public const string Expired = "cargo.expired.v1";
}
