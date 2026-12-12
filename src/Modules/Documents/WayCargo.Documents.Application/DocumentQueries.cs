using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Domain;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;

namespace WayCargo.Documents.Application;

public sealed record GetDownloadLink(Guid Id) : IQuery<Result<DownloadLink>>;

public sealed record ListMyDocuments(Guid? After, int Limit) : IQuery<Result<Page<DocumentDetails>>>;

public sealed record ListDocumentsForReview(Guid? After, int Limit) : IQuery<Result<Page<ReviewItem>>>;

public sealed class DocumentQueries(ICurrentActor currentActor, IActorReader actors, DocumentAccess access,
    IDocumentStore store, IDocumentObjectStore objects, IDocumentTransaction transaction, DocumentSettings settings,
    IContactReader contacts, IVehicleReadService vehicles)
    : IQueryHandler<GetDownloadLink, Result<DownloadLink>>,
      IQueryHandler<ListMyDocuments, Result<Page<DocumentDetails>>>,
      IQueryHandler<ListDocumentsForReview, Result<Page<ReviewItem>>>
{
    // Rights are checked on every request; a link already given out works until it expires.
    public async Task<Result<DownloadLink>> HandleAsync(GetDownloadLink query, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        if (!actor.IsSuccess)
        {
            return Result<DownloadLink>.Failure(actor.Error);
        }

        var document = await store.GetAsync(query.Id, ReadMode.Snapshot, ct);
        if (document is null || !await access.CanReadAsync(actor.Value, document, ct))
        {
            return Result<DownloadLink>.Failure(new(ErrorCodes.NotFound, query.Id));
        }

        var expiresAt = await transaction.UtcNowAsync(ct) + settings.DownloadUrlLifetime;
        var url = await objects.CreateDownloadUrlAsync(document.ObjectKey,
            $"document-{document.Id:N}{DocumentFiles.Extension(document.Format)}", expiresAt, ct);
        return Result<DownloadLink>.Success(new(url, expiresAt));
    }

    public async Task<Result<Page<DocumentDetails>>> HandleAsync(ListMyDocuments query, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        if (!actor.IsSuccess)
        {
            return Result<Page<DocumentDetails>>.Failure(actor.Error);
        }

        if (!IsLimit(query.Limit))
        {
            return Result<Page<DocumentDetails>>.Failure(new(ErrorCodes.BadRequest));
        }

        var rows = await store.ListByOwnerAsync(actor.Value.Id, query.After, query.Limit + 1, ct);
        var items = rows.Take(query.Limit).ToArray();
        return Result<Page<DocumentDetails>>.Success(new([.. items.Select(row =>
            DocumentDetails.From(row.Document, row.Current))], rows.Length > query.Limit ? items[^1].Document.Id : null));
    }

    public async Task<Result<Page<ReviewItem>>> HandleAsync(ListDocumentsForReview query, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        if (!actor.IsSuccess)
        {
            return Result<Page<ReviewItem>>.Failure(actor.Error);
        }

        if (!actor.Value.Roles.Contains(BusinessRole.Administrator))
        {
            return Result<Page<ReviewItem>>.Failure(new(ErrorCodes.Forbidden));
        }

        if (!IsLimit(query.Limit))
        {
            return Result<Page<ReviewItem>>.Failure(new(ErrorCodes.BadRequest));
        }

        var rows = await store.ListForReviewAsync(query.After, query.Limit + 1, ct);
        var items = rows.Take(query.Limit).ToArray();
        var review = new List<ReviewItem>(items.Length);
        foreach (var document in items)
        {
            var owner = await contacts.GetAsync(document.OwnerId, ct);
            var vehicle = document.Purpose == DocumentPurpose.VehicleDocument
                ? await vehicles.GetAsync(document.SubjectId, ReadMode.Snapshot, ct)
                : null;
            review.Add(new(document.Id, document.Version, document.OwnerId, document.Purpose, document.SubjectId,
                document.Format, document.SizeBytes, document.CreatedAt, owner?.DisplayName,
                vehicle is null ? null : new(vehicle.BodyKind, vehicle.MaxPayloadKg)));
        }

        return Result<Page<ReviewItem>>.Success(new([.. review], rows.Length > query.Limit ? items[^1].Id : null));
    }

    private bool IsLimit(int limit) => limit >= 1 && limit <= settings.MaxPageSize;

    private async Task<Result<ActorSnapshot>> ActorAsync(CancellationToken ct)
    {
        if (currentActor.UserId is not { } userId)
        {
            return Result<ActorSnapshot>.Failure(new(ErrorCodes.Unauthorized));
        }

        var actor = await actors.GetAsync(userId, ReadMode.Snapshot, ct);
        return DocumentAccess.Enabled(actor) is { } disabled
            ? Result<ActorSnapshot>.Failure(disabled)
            : Result<ActorSnapshot>.Success(actor!);
    }
}

// Server-side admission checks for Fleet, Trips, Matching and Orders. Never returns file contents.
public sealed class DocumentReader(IDocumentStore store, IDocumentTransaction transaction) : IDocumentReader
{
    public async Task<DocumentSnapshot?> GetAsync(Guid documentId, ReadMode mode, CancellationToken ct)
    {
        RequireTransaction(mode);
        return (await store.GetAsync(documentId, mode, ct))?.ToSnapshot();
    }

    // Both subjects need a current Approved document. ForUpdate locks the subject rows in a fixed order
    // (driver licence, then vehicle), the same order a replacement or a decision uses.
    public async Task<DocumentEligibility?> GetEligibilityAsync(Guid driverId, Guid vehicleId, ReadMode mode,
        CancellationToken ct)
    {
        RequireTransaction(mode);
        var licence = await CurrentAsync(DocumentPurpose.DriverLicense, driverId, mode, ct);
        var vehicle = await CurrentAsync(DocumentPurpose.VehicleDocument, vehicleId, mode, ct);
        return licence is { State: DocumentState.Approved } && licence.OwnerId == driverId &&
            vehicle is { State: DocumentState.Approved } && vehicle.OwnerId == driverId
            ? new(licence.Id, licence.Version, vehicle.Id, vehicle.Version)
            : null;
    }

    private async Task<DocumentRecord?> CurrentAsync(DocumentPurpose purpose, Guid subjectId, ReadMode mode,
        CancellationToken ct)
    {
        var current = mode == ReadMode.ForUpdate
            ? await store.LockSubjectAsync(purpose, subjectId, ct)
            : await store.GetCurrentAsync(purpose, subjectId, ct);
        return current is { } id ? await store.GetAsync(id, mode, ct) : null;
    }

    private void RequireTransaction(ReadMode mode)
    {
        if (mode == ReadMode.ForUpdate && !transaction.InTransaction)
        {
            throw new InvalidOperationException("ForUpdate requires the shared command transaction.");
        }
    }
}

// Worker: deletes objects whose upload never reached committed metadata.
public sealed class OrphanSweeper(IDocumentStore store, IDocumentObjectStore objects, IDocumentTransaction transaction,
    DocumentSettings settings)
{
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        int removed = 0;
        foreach (var objectKey in await store.StaleIntentsAsync(settings.OrphanAge, settings.SweepBatchSize, ct))
        {
            removed += await transaction.ExecuteAsync(async token =>
            {
                if (!await store.LockIntentAsync(objectKey, skipLocked: true, token))
                    return 0;

                bool orphaned = !await store.HasDocumentAsync(objectKey, token);
                if (orphaned)
                    await objects.DeleteAsync(objectKey, token);

                await store.RemoveIntentAsync(objectKey, token);
                return orphaned ? 1 : 0;
            }, _ => true, ct);
        }

        return removed;
    }
}
