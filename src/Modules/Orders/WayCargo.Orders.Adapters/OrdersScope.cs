using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Orders.Application;

namespace WayCargo.Orders.Infrastructure;

internal sealed class OrdersScope(PostgresUnitOfWork unitOfWork, PostgresIdempotencyStore keys, PostgresOutbox outbox)
    : IOrdersScope
{
    public Guid CorrelationId { get; private set; } = Guid.CreateVersion7();
    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        if (unitOfWork.CurrentTransaction is null) CorrelationId = Guid.CreateVersion7();
        return unitOfWork.ExecuteAsync(work, ct);
    }
    public Task<DateTimeOffset> UtcNowAsync(CancellationToken ct) => unitOfWork.DatabaseNowAsync(ct);
    public async Task<OrdersReplay?> FindAsync(OrdersRequest key, CancellationToken ct) =>
        await keys.FindAsync<OrdersReply>(Key(key), ct) is { } replay ? new(replay.RequestHash, replay.Response) : null;
    public async Task<OrdersReplay?> ReserveAsync(OrdersRequest key, CancellationToken ct) =>
        await keys.ReserveAsync<OrdersReply>(Key(key), ct) is { } replay ? new(replay.RequestHash, replay.Response) : null;
    public Task CompleteAsync(OrdersRequest key, OrdersReply reply, CancellationToken ct) => keys.CompleteAsync(Key(key), reply, ct);
    public Task AppendAsync<T>(IntegrationEvent<T> message, CancellationToken ct) where T : IIntegrationEventPayload => outbox.AppendAsync(message, ct);
    private static IdempotencyKey Key(OrdersRequest key) => new(key.ActorId, key.Operation, key.Key, key.Hash);
}

internal sealed class OrdersFingerprint : IOrdersFingerprint
{
    public string Hash<T>(T value) => WireJson.Sha256(value);
}
