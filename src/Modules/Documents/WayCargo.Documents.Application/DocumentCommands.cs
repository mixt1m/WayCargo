using System.Collections.Immutable;
using System.Security.Cryptography;

using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Domain;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Documents.Application;

public sealed record UploadDocument(DocumentPurpose Purpose, Guid SubjectId, FileFormat Format,
    ReadOnlyMemory<byte> Content, string Key) : ICommand<Result<DocumentDetails>>;

public sealed record ReviewDocument(Guid Id, bool Approve, string? Reason, Func<long, Error?> CheckVersion,
    string Key, string RequestHash) : ICommand<Result<DocumentDetails>>;

// Who may attach a file to a subject and who may read it. Hidden subjects look missing.
public sealed class DocumentAccess(IVehicleReadService vehicles, IOrderReadService orders)
{
    public async Task<Error?> CanUploadAsync(ActorSnapshot actor, DocumentPurpose purpose, Guid subjectId,
        CancellationToken ct)
    {
        if (!Enum.IsDefined(purpose) || subjectId == Guid.Empty)
        {
            return new(ErrorCodes.InvalidInput);
        }

        switch (purpose)
        {
            case DocumentPurpose.DriverLicense:
                return !actor.Roles.Contains(BusinessRole.Driver) ? new(ErrorCodes.Forbidden)
                    : subjectId != actor.Id ? new(ErrorCodes.NotFound, subjectId)
                    : null;
            case DocumentPurpose.VehicleDocument:
                if (!actor.Roles.Contains(BusinessRole.Driver))
                {
                    return new(ErrorCodes.Forbidden);
                }

                var vehicle = await vehicles.GetAsync(subjectId, ReadMode.Snapshot, ct);
                return vehicle is { Active: true } && vehicle.DriverId == actor.Id
                    ? null
                    : new(ErrorCodes.NotFound, subjectId);
            default:
                var order = await orders.GetAsync(subjectId, ReadMode.Snapshot, ct);
                bool allowed = order is not null && (order.DriverId == actor.Id ||
                    purpose == DocumentPurpose.DisputeEvidence && order.ShipperId == actor.Id);
                return allowed ? null : new(ErrorCodes.NotFound, subjectId);
        }
    }

    // Profile and vehicle documents: owner and administrator. Evidence: parties of its order and administrator.
    public async Task<bool> CanReadAsync(ActorSnapshot actor, DocumentRecord document, CancellationToken ct)
    {
        if (actor.Roles.Contains(BusinessRole.Administrator))
        {
            return true;
        }

        if (DocumentRules.NeedsReview(document.Purpose))
        {
            return document.OwnerId == actor.Id;
        }

        var order = await orders.GetAsync(document.SubjectId, ReadMode.Snapshot, ct);
        return order is not null && (order.DriverId == actor.Id || order.ShipperId == actor.Id);
    }

    public static Error? Enabled(ActorSnapshot? actor) => actor is { Enabled: true } ? null : new(ErrorCodes.AccountSuspended);
}

// Lock order: idempotency key → Identity user → Documents subject → document.
public sealed class DocumentCommands(ICurrentActor currentActor, IActorReader actors, DocumentAccess access,
    IDocumentStore store, IDocumentObjectStore objects, IDocumentTransaction transaction, IAdministrativeAuditWriter audit)
    : ICommandHandler<UploadDocument, Result<DocumentDetails>>,
      ICommandHandler<ReviewDocument, Result<DocumentDetails>>
{
    public async Task<Result<DocumentDetails>> HandleAsync(UploadDocument command, CancellationToken ct)
    {
        if (currentActor.UserId is not { } userId)
        {
            return Failure(new(ErrorCodes.Unauthorized));
        }

        if (command.Content.Length is < 1 or > DocumentFiles.MaxBytes)
        {
            return Failure(new(ErrorCodes.InvalidInput));
        }

        // Checked before the bytes leave the server, and again under the user's lock.
        var actor = await actors.GetAsync(userId, ReadMode.Snapshot, ct);
        if ((DocumentAccess.Enabled(actor) ?? await access.CanUploadAsync(actor!, command.Purpose, command.SubjectId, ct))
            is { } denied)
        {
            return Failure(denied);
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(command.Content.Span));
        var key = new DocumentRequestKey(userId, DocumentOperations.Upload, command.Key,
            Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"{command.Purpose}|{command.SubjectId:D}|{command.Format}|{sha256}"))));
        if (await transaction.FindAsync(key, ct) is { } earlier)
        {
            return Replay(earlier, key);
        }

        string objectKey = NewObjectKey();
        await transaction.ExecuteAsync(async token =>
        {
            await store.AddIntentAsync(objectKey, token);
            return true;
        }, _ => true, ct);

        bool uploaded = false;
        bool used = false;
        try
        {
            var result = await transaction.ExecuteAsync(async token =>
            {
                if (!await store.LockIntentAsync(objectKey, skipLocked: false, token))
                {
                    return Failure(new(ErrorCodes.ProviderUnavailable));
                }

                // Keep the durable intent locked through S3 PUT and metadata commit.
                await objects.PutAsync(objectKey, command.Content, DocumentFiles.MediaType(command.Format), token);
                uploaded = true;

                if (await transaction.ReserveAsync(key, token) is { } replay)
                {
                    return Replay(replay, key);
                }

                var locked = await actors.GetAsync(userId, ReadMode.ForUpdate, token);
                if ((DocumentAccess.Enabled(locked) ??
                    await access.CanUploadAsync(locked!, command.Purpose, command.SubjectId, token)) is { } refused)
                {
                    return Failure(refused);
                }

                var document = DocumentRecord.Upload(userId, command.SubjectId, command.Purpose, objectKey,
                    command.Format, command.Content.Length, sha256, await transaction.UtcNowAsync(token));
                bool reviewed = DocumentRules.NeedsReview(command.Purpose);
                if (reviewed)
                {
                    // A replacement becomes the subject's only current document; an earlier approval does not carry over.
                    await store.LockSubjectAsync(command.Purpose, command.SubjectId, token);
                }

                await store.InsertAsync(document, token);
                if (reviewed)
                {
                    await store.SetCurrentAsync(command.Purpose, command.SubjectId, document.Id, token);
                }

                await store.RemoveIntentAsync(objectKey, token);
                var details = DocumentDetails.From(document, reviewed);
                await transaction.CompleteAsync(key, details, token);
                used = true;
                return Result<DocumentDetails>.Success(details);
            }, result => result.IsSuccess, ct);
            return result;
        }
        finally
        {
            if (uploaded && !used)
            {
                await DiscardAsync(objectKey);
            }
        }
    }

    public Task<Result<DocumentDetails>> HandleAsync(ReviewDocument command, CancellationToken ct)
    {
        if (currentActor.UserId is not { } adminId)
        {
            return Task.FromResult(Failure(new(ErrorCodes.Unauthorized)));
        }

        var key = new DocumentRequestKey(adminId, DocumentOperations.Review, command.Key, command.RequestHash);
        return transaction.ExecuteAsync(async token =>
        {
            var replay = await transaction.ReserveAsync(key, token);
            var admin = await actors.GetAsync(adminId, ReadMode.ForUpdate, token);
            if (DocumentAccess.Enabled(admin) is { } disabled)
            {
                return Failure(disabled);
            }

            if (!admin!.Roles.Contains(BusinessRole.Administrator))
            {
                return Failure(new(ErrorCodes.Forbidden));
            }

            if (replay is not null)
            {
                return Replay(replay, key);
            }

            if (!command.Approve && !DocumentRules.IsReason(command.Reason))
            {
                return Failure(new(ErrorCodes.InvalidInput, command.Id,
                    ImmutableDictionary<string, ImmutableArray<string>>.Empty.Add("reason",
                        ["Explain the rejection in up to 500 characters."])));
            }

            var found = await store.GetAsync(command.Id, ReadMode.Snapshot, token);
            if (found is null || !DocumentRules.NeedsReview(found.Purpose))
            {
                return Failure(new(ErrorCodes.NotFound, command.Id));
            }

            var current = await store.LockSubjectAsync(found.Purpose, found.SubjectId, token);
            var document = (await store.GetAsync(command.Id, ReadMode.ForUpdate, token))!;
            if (command.CheckVersion(document.Version) is { } precondition)
            {
                return Failure(precondition);
            }

            // A replaced document is no longer decided on: its subject needs the new file reviewed.
            if (current != document.Id)
            {
                return Failure(new(ErrorCodes.StateConflict, command.Id));
            }

            var now = await transaction.UtcNowAsync(token);
            if (document.Review(command.Approve, adminId, command.Reason, now, out var decided) is { } refusal)
            {
                return Failure(new(refusal, command.Id));
            }

            await store.UpdateAsync(decided, document.Version, token);
            var correlation = Guid.CreateVersion7();
            await audit.AppendAsync(new(adminId, command.Approve ? "document.approved" : "document.rejected",
                decided.Id, command.Approve ? "ApprovedAfterManualVerification" : command.Reason!.Trim(),
                correlation, now), token);
            await transaction.AppendAsync(new(Guid.CreateVersion7(), DocumentsEventTypes.Reviewed,
                IntegrationEvent<DocumentReviewed>.CurrentSchemaVersion, decided.Id, decided.Version, now, correlation,
                correlation, new(decided.Id, decided.OwnerId, decided.SubjectId, decided.Purpose, decided.State)), token);
            var details = DocumentDetails.From(decided, true);
            await transaction.CompleteAsync(key, details, token);
            return Result<DocumentDetails>.Success(details);
        }, result => result.IsSuccess, ct);
    }

    // Best effort: an intent left behind is collected by the sweeper.
    private async Task DiscardAsync(string objectKey)
    {
        try
        {
            await transaction.ExecuteAsync(async token =>
            {
                if (!await store.LockIntentAsync(objectKey, skipLocked: true, token) ||
                    await store.HasDocumentAsync(objectKey, token))
                    return true;

                await objects.DeleteAsync(objectKey, token);
                await store.RemoveIntentAsync(objectKey, token);
                return true;
            }, _ => true, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The intent row still names the object.
        }
    }

    // Random, unguessable and unrelated to the owner, subject or file name.
    private static string NewObjectKey() =>
        $"documents/{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20))}";

    private static Result<DocumentDetails> Replay(DocumentReplay replay, DocumentRequestKey key) =>
        replay.RequestHash == key.RequestHash && replay.Response is { } response
            ? Result<DocumentDetails>.Success(response)
            : Failure(new(ErrorCodes.StateConflict));

    private static Result<DocumentDetails> Failure(Error error) => Result<DocumentDetails>.Failure(error);
}
