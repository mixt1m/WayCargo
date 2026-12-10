using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;

namespace WayCargo.Orders.Application;

public sealed record OrderHistoryEntry(long Version, OrderState State, DateTimeOffset OccurredAt,
    Guid? ActorId, string? Reason);

public interface IOrderStore
{
    Task<OrderRecord?> ReadOrderAsync(Guid id, ReadMode mode, CancellationToken ct);
    Task SaveOrderAsync(OrderRecord order, long expectedVersion, Guid? actorId, string? auditReason, CancellationToken ct);
    Task<ImmutableArray<OrderRecord>> ListOrdersAsync(Guid actor, bool driver, bool shipper, bool admin,
        Guid? after, int limit, CancellationToken ct);
    Task<ImmutableArray<OrderHistoryEntry>> HistoryAsync(Guid id, long after, int limit, CancellationToken ct);
    Task<ImmutableArray<Guid>> DueOrdersAsync(int limit, CancellationToken ct);
}
