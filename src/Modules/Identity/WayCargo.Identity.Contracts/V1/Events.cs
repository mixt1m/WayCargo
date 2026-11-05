using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Identity.Contracts.V1;

public sealed record UserSuspended(Guid UserId) : IIntegrationEventPayload;

public static class IdentityEventTypes
{
    public const string Suspended = "user.suspended.v1";
}
