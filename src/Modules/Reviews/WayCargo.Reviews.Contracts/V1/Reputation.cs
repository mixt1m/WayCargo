namespace WayCargo.Reviews.Contracts.V1;

public enum ReviewRecipientRole
{
    Driver,
    Shipper
}

public sealed record ReputationSummary(long Count, decimal? Average);
public sealed record PublicReview(Guid Id, int Rating, string? Comment, DateTimeOffset CreatedAt);
public sealed record ReviewPosition(DateTimeOffset CreatedAt, Guid Id);
public sealed record ReputationPage(IReadOnlyList<PublicReview> Items, ReviewPosition? Next,
    ReputationSummary Summary);

// Trusted reads. The caller authorizes the viewer before passing the shipper ID.
public interface IShipperReputationReader
{
    Task<ReputationSummary> GetSummaryAsync(Guid shipperId, CancellationToken ct);
    Task<ReputationPage> GetPageAsync(Guid shipperId, int limit, ReviewPosition? after, CancellationToken ct);
}
