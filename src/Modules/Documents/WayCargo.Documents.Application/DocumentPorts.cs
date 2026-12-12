using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Domain;

namespace WayCargo.Documents.Application;

public sealed record DocumentRequestKey(Guid ActorId, string Operation, string Key, string RequestHash);

public sealed record DocumentReplay(string RequestHash, DocumentDetails? Response);

// The shared PostgreSQL transaction: idempotency, database clock and Outbox.
public interface IDocumentTransaction
{
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, Func<T, bool> shouldCommit, CancellationToken ct);

    bool InTransaction { get; }

    Task<DateTimeOffset> UtcNowAsync(CancellationToken ct);

    // Outside a transaction: a committed earlier request, if any.
    Task<DocumentReplay?> FindAsync(DocumentRequestKey key, CancellationToken ct);

    // Null when the key is now reserved by this transaction.
    Task<DocumentReplay?> ReserveAsync(DocumentRequestKey key, CancellationToken ct);

    Task CompleteAsync(DocumentRequestKey key, DocumentDetails response, CancellationToken ct);

    Task AppendAsync(IntegrationEvent<DocumentReviewed> message, CancellationToken ct);
}

public sealed record DocumentPage(ImmutableArray<DocumentRecord> Items, Guid? NextId);

public interface IDocumentStore
{
    Task<DocumentRecord?> GetAsync(Guid id, ReadMode mode, CancellationToken ct);

    Task InsertAsync(DocumentRecord document, CancellationToken ct);

    Task UpdateAsync(DocumentRecord document, long expectedVersion, CancellationToken ct);

    // Creates the subject row if needed and locks it; returns the current document ID.
    Task<Guid?> LockSubjectAsync(DocumentPurpose purpose, Guid subjectId, CancellationToken ct);

    Task<Guid?> GetCurrentAsync(DocumentPurpose purpose, Guid subjectId, CancellationToken ct);

    Task SetCurrentAsync(DocumentPurpose purpose, Guid subjectId, Guid documentId, CancellationToken ct);

    Task<ImmutableArray<(DocumentRecord Document, bool Current)>> ListByOwnerAsync(Guid ownerId, Guid? after,
        int limit, CancellationToken ct);

    // Pending documents that are still current for their subject, oldest first.
    Task<ImmutableArray<DocumentRecord>> ListForReviewAsync(Guid? after, int limit, CancellationToken ct);

    // Upload intents: a key is recorded before the object is written and removed with the metadata,
    // so an object left behind by a failure is found and deleted later.
    Task AddIntentAsync(string objectKey, CancellationToken ct);

    Task<bool> LockIntentAsync(string objectKey, bool skipLocked, CancellationToken ct);

    Task RemoveIntentAsync(string objectKey, CancellationToken ct);

    Task<ImmutableArray<string>> StaleIntentsAsync(TimeSpan age, int limit, CancellationToken ct);

    Task<bool> HasDocumentAsync(string objectKey, CancellationToken ct);
}

// Private bucket. No call happens inside a database transaction.
public interface IDocumentObjectStore
{
    Task PutAsync(string objectKey, ReadOnlyMemory<byte> content, string mediaType, CancellationToken ct);

    Task DeleteAsync(string objectKey, CancellationToken ct);

    Task<Uri> CreateDownloadUrlAsync(string objectKey, string fileName, DateTimeOffset expiresAt, CancellationToken ct);
}

public sealed record DocumentSettings
{
    public TimeSpan DownloadUrlLifetime { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan OrphanAge { get; init; } = TimeSpan.FromMinutes(15);
    public int SweepBatchSize { get; init; } = 100;
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxPageSize { get; init; } = 100;
}

public static class DocumentOperations
{
    public const string Upload = "documents.upload";
    public const string Review = "documents.review";
}

public sealed record DocumentDetails(Guid Id, long Version, DocumentPurpose Purpose, Guid SubjectId,
    DocumentState State, FileFormat Format, int SizeBytes, DateTimeOffset CreatedAt, bool Current,
    DateTimeOffset? ReviewedAt, string? RejectionReason)
{
    public static DocumentDetails From(DocumentRecord document, bool current) => new(document.Id, document.Version,
        document.Purpose, document.SubjectId, document.State, document.Format, document.SizeBytes, document.CreatedAt,
        current, document.ReviewedAt, document.RejectionReason);
}

// What the administrator needs to compare the file with: its owner and, for a vehicle document, the vehicle.
public sealed record ReviewItem(Guid Id, long Version, Guid OwnerId, DocumentPurpose Purpose, Guid SubjectId,
    FileFormat Format, int SizeBytes, DateTimeOffset CreatedAt, string? OwnerName, ReviewVehicle? Vehicle);

public sealed record ReviewVehicle(string BodyKind, decimal MaxPayloadKg);

public sealed record DownloadLink(Uri Url, DateTimeOffset ExpiresAt);

public sealed record Page<T>(ImmutableArray<T> Items, Guid? NextId);
