namespace WayCargo.Administration.Contracts.V1;

public sealed record AdministrativeAction(Guid ActorId, string Operation, Guid ResourceId, string Reason,
    Guid CorrelationId, DateTimeOffset OccurredAt);

public interface IAdministrativeAuditWriter
{
    // Appends in the caller's PostgreSQL transaction.
    Task AppendAsync(AdministrativeAction action, CancellationToken ct);
}
