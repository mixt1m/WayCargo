using WayCargo.Administration.Application;
using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;

namespace WayCargo.Administration.Infrastructure;

internal sealed class DisputeEvents(PostgresUnitOfWork unitOfWork, PostgresOutbox outbox) : IDisputeEvents
{
    public Task<DateTimeOffset> UtcNowAsync(CancellationToken ct) => unitOfWork.DatabaseNowAsync(ct);

    public Task PublishAsync(Dispute dispute, string type, DateTimeOffset now, Guid correlation, CancellationToken ct) =>
        outbox.AppendAsync(new IntegrationEvent<DisputeChanged>(Guid.CreateVersion7(), type, 1, dispute.Id, dispute.Version,
            now, correlation, correlation, new(dispute.Id, dispute.OrderId)), ct);
}
