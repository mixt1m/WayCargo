using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Orders.Contracts.V1;

public sealed record ApplicationChanged(Guid ApplicationId, Guid CargoId, Guid TripId,
    Guid DriverId, Guid ShipperId, ApplicationState State, DateTimeOffset ExpiresAt,
    Guid? OrderId = null, string? ReasonCode = null) : IIntegrationEventPayload
{
    public ApplicationState State { get; } = State != ApplicationState.Approved
        ? State
        : throw new ArgumentException("Use the approved payload with a required order ID.", nameof(State));
}

public sealed record ApplicationApproved(Guid ApplicationId, Guid CargoId, Guid TripId,
    Guid DriverId, Guid ShipperId, ApplicationState State, DateTimeOffset ExpiresAt, Guid OrderId,
    string? ReasonCode = null) : IIntegrationEventPayload
{
    public ApplicationState State { get; } = State == ApplicationState.Approved
        ? State
        : throw new ArgumentException("Expected Approved.", nameof(State));

    public Guid OrderId { get; } = OrderId != Guid.Empty
        ? OrderId
        : throw new ArgumentException("Expected the ID of the created order.", nameof(OrderId));
}

public sealed record OrderChanged(Guid OrderId, Guid ApplicationId, Guid CargoId, Guid TripId,
    Guid DriverId, Guid ShipperId, OrderState State, string? ReasonCode = null) : IIntegrationEventPayload;

public static class OrdersEventTypes
{
    public const string ApplicationSubmitted = "application.submitted.v1";
    public const string ApplicationApproved = "application.approved.v1";
    public const string ApplicationRejected = "application.rejected.v1";
    public const string ApplicationWithdrawn = "application.withdrawn.v1";
    public const string ApplicationExpired = "application.expired.v1";
    public const string ApplicationInvalidated = "application.invalidated.v1";
    public const string OrderConfirmed = "order.confirmed.v1";
    public const string OrderLoaded = "order.loaded.v1";
    public const string OrderInTransit = "order.in-transit.v1";
    public const string OrderDelivered = "order.delivered.v1";
    public const string OrderClosed = "order.closed.v1";
    public const string OrderCancelled = "order.cancelled.v1";
}
