using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.Orders.Contracts.V1;

public enum ApplicationState
{
    Pending,
    Approved,
    Rejected,
    Withdrawn,
    Expired,
    Invalidated
}

public enum OrderState
{
    Confirmed,
    Loaded,
    InTransit,
    Delivered,
    Closed,
    Cancelled
}

public sealed record OrderAccessSnapshot(Guid Id, long Version, Guid CargoId, Guid TripId,
    Guid VehicleId, Guid DriverId, Guid ShipperId, OrderState State,
    DateTimeOffset ConfirmedAt, DateTimeOffset? EndedAt);

public interface IOrderReadService
{
    Task<OrderAccessSnapshot?> GetAsync(Guid orderId, ReadMode mode, CancellationToken ct);
}

public interface ITripOrderStatusReader
{
    // The caller holds the Trips root lock in the shared transaction.
    Task<bool> HasOutstandingOrdersAsync(Guid tripId, CancellationToken ct);
}

public interface ITrackingAccessPolicy
{
    Task<Window?> GetVisibleWindowAsync(Guid orderId, Guid viewerId, CancellationToken ct);
}

public interface IApplicationInvalidationPort
{
    Task InvalidateForCargoAsync(Guid cargoId, long newCargoVersion, string reason,
        CancellationToken ct);
}

public interface IOrderDisputePort
{
    Task SetOpenDisputeAsync(Guid orderId, long expectedVersion, bool isOpen, CancellationToken ct);
}
