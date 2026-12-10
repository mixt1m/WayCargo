using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Administration.Application;

public sealed record Dispute(Guid Id, Guid OrderId, Guid DriverId, Guid ShipperId, Guid OpenedBy,
    DateTimeOffset OpenedAt, string Reason, Guid[] EvidenceIds, long Version, Guid? ResolvedBy,
    DateTimeOffset? ResolvedAt, string? Resolution)
{
    public bool IsOpen => ResolvedAt is null;
}

public interface IDisputeStore
{
    Task<Dispute?> GetAsync(Guid id, bool forUpdate, CancellationToken ct);
    Task<Dispute> OpenAsync(OrderAccessSnapshot order, Guid actor, string reason, Guid[] evidence,
        DateTimeOffset now, CancellationToken ct);
    Task<Dispute> ResolveAsync(Dispute dispute, Guid actor, string resolution, DateTimeOffset now, CancellationToken ct);
}

public interface IDisputeEvents
{
    Task<DateTimeOffset> UtcNowAsync(CancellationToken ct);
    Task PublishAsync(Dispute dispute, string type, DateTimeOffset now, Guid correlation, CancellationToken ct);
}
