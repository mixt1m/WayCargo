using WayCargo.Administration.Contracts.V1;

namespace WayCargo.Administration.Infrastructure;

internal sealed class AuditWriter(AdministrationStore store) : IAdministrativeAuditWriter
{
    public Task AppendAsync(AdministrativeAction action, CancellationToken ct) =>
        store.AuditAsync(action.ActorId, action.Operation, action.ResourceId, action.Reason, action.CorrelationId,
            action.OccurredAt, ct);
}
