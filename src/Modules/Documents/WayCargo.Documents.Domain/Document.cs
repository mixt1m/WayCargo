using WayCargo.Documents.Contracts.V1;

namespace WayCargo.Documents.Domain;

public enum FileFormat
{
    Pdf,
    Jpeg,
    Png
}

public static class DocumentFiles
{
    // Inclusive limit from the spec, counted on the bytes actually read.
    public const int MaxBytes = 10_000_000;
    public const int MaxFileNameLength = 255;

    // The signature decides; the client's extension and media type must agree with it.
    public static FileFormat? Detect(ReadOnlySpan<byte> content, string? fileName, string? contentType)
    {
        FileFormat? signature = content switch
        {
            [0x25, 0x50, 0x44, 0x46, 0x2D, ..] => FileFormat.Pdf,
            [0xFF, 0xD8, 0xFF, ..] => FileFormat.Jpeg,
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => FileFormat.Png,
            _ => null
        };
        if (signature is not { } format || fileName is null || fileName.Length > MaxFileNameLength)
        {
            return null;
        }

        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        string? media = contentType?.Split(';')[0].Trim().ToLowerInvariant();
        bool matches = format switch
        {
            FileFormat.Pdf => extension == ".pdf" && media == "application/pdf",
            FileFormat.Jpeg => extension is ".jpg" or ".jpeg" && media == "image/jpeg",
            _ => extension == ".png" && media == "image/png"
        };
        return matches ? format : null;
    }

    public static string MediaType(FileFormat format) => format switch
    {
        FileFormat.Pdf => "application/pdf",
        FileFormat.Jpeg => "image/jpeg",
        _ => "image/png"
    };

    public static string Extension(FileFormat format) => format switch
    {
        FileFormat.Pdf => ".pdf",
        FileFormat.Jpeg => ".jpg",
        _ => ".png"
    };
}

public static class DocumentRules
{
    public const int MaxReasonLength = 500;

    // Profile and vehicle documents need an administrator's decision; evidence is available at once.
    public static bool NeedsReview(DocumentPurpose purpose) =>
        purpose is DocumentPurpose.DriverLicense or DocumentPurpose.VehicleDocument;

    public static DocumentState InitialState(DocumentPurpose purpose) =>
        NeedsReview(purpose) ? DocumentState.Pending : DocumentState.Available;

    public static bool IsReason(string? reason) =>
        reason is not null && reason.Trim().Length > 0 && reason.Length <= MaxReasonLength &&
        !reason.Any(char.IsControl);
}

public sealed record DocumentRecord(Guid Id, long Version, Guid OwnerId, Guid SubjectId, DocumentPurpose Purpose,
    DocumentState State, string ObjectKey, FileFormat Format, int SizeBytes, string Sha256, DateTimeOffset CreatedAt,
    Guid? ReviewerId = null, DateTimeOffset? ReviewedAt = null, string? RejectionReason = null)
{
    public static DocumentRecord Upload(Guid ownerId, Guid subjectId, DocumentPurpose purpose, string objectKey,
        FileFormat format, int sizeBytes, string sha256, DateTimeOffset now)
    {
        if (sizeBytes is < 1 or > DocumentFiles.MaxBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes));
        }

        return new(Guid.CreateVersion7(), 1, ownerId, subjectId, purpose, DocumentRules.InitialState(purpose),
            objectKey, format, sizeBytes, sha256, now);
    }

    public DocumentSnapshot ToSnapshot() => new(Id, Version, OwnerId, SubjectId, Purpose, State);

    // Null when accepted; otherwise the shared error code. Only a pending document can be decided once.
    public string? Review(bool approve, Guid reviewerId, string? reason, DateTimeOffset now, out DocumentRecord decided)
    {
        decided = this;
        if (State != DocumentState.Pending)
        {
            return "StateConflict";
        }

        if (!approve && !DocumentRules.IsReason(reason))
        {
            return "InvalidInput";
        }

        decided = this with
        {
            Version = checked(Version + 1),
            State = approve ? DocumentState.Approved : DocumentState.Rejected,
            ReviewerId = reviewerId,
            ReviewedAt = now,
            RejectionReason = approve ? null : reason!.Trim()
        };
        return null;
    }
}
