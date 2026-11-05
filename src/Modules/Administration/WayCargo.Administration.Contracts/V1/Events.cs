using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Administration.Contracts.V1;

public sealed record DisputeChanged(Guid DisputeId, Guid OrderId) : IIntegrationEventPayload;

public static class AdministrationEventTypes
{
    public const string DisputeOpened = "dispute.opened.v1";
    public const string DisputeResolved = "dispute.resolved.v1";
}
