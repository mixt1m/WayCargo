using WayCargo.BuildingBlocks.Application;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Orders.Contracts.V2;

public sealed record PrimaryApplicationChanged(Guid ApplicationId, Guid CargoId, Guid DriverId, Guid ShipperId,
    ApplicationState State, DateTimeOffset ExpiresAt, string? ReasonCode = null) : IIntegrationEventPayload
{
    public ApplicationState State { get; } = State != ApplicationState.Approved
        ? State
        : throw new ArgumentException("Use the approved payload with a required trip and order ID.", nameof(State));
}

public static class PrimaryApplicationEventTypes
{
    public const string Submitted = "application.submitted.v2";
    public const string Rejected = "application.rejected.v2";
    public const string Withdrawn = "application.withdrawn.v2";
    public const string Expired = "application.expired.v2";
    public const string Invalidated = "application.invalidated.v2";
}
