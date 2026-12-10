namespace WayCargo.Orders.Contracts.V1;

public sealed record OrderHistoryPosition(Guid OrderId, long Version);

public sealed record OrderHistoryRevision(Guid OrderId, long Version, OrderState State, DateTimeOffset OccurredAt);

public interface IOrderHistoryProjectionSource
{
    Task<long?> GetCurrentVersionAsync(Guid orderId, CancellationToken ct);
    Task<IReadOnlyList<OrderHistoryRevision>> ReadAsync(Guid orderId, long after, long through, int limit, CancellationToken ct);
    Task<IReadOnlyList<OrderHistoryRevision>> ScanAsync(OrderHistoryPosition? after, int limit, CancellationToken ct);
}
