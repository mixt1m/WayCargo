using System.Collections.Immutable;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Documents.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Domain;

namespace WayCargo.Documents.Presentation;

public sealed record RejectRequest(string Reason);

public sealed record DocumentListPage<T>(ImmutableArray<T> Items, string? NextCursor);

internal sealed record UploadForm(string? Purpose, string? SubjectId, string? FileName, string? ContentType,
    byte[]? Content);

public static class DocumentEndpoints
{
    // Multipart framing and the two small fields on top of the 10 000 000-byte file.
    private const long MaxRequestBytes = DocumentFiles.MaxBytes + 64 * 1024;

    public static IEndpointRouteBuilder MapDocuments(this IEndpointRouteBuilder endpoints)
    {
        var documents = endpoints.MapGroup("/api/v1/documents").WithTags("Documents").RequireAuthorization();
        documents.MapPost("", UploadAsync).WithName("DocumentsUpload").Accepts<IFormFile>("multipart/form-data")
            .Produces<DocumentDetails>(201).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(413).ProducesProblem(415).ProducesProblem(422)
            .DisableAntiforgery();
        documents.MapGet("/mine", ListMineAsync).WithName("DocumentsListMine")
            .Produces<DocumentListPage<DocumentDetails>>().ProducesProblem(400).ProducesProblem(401);
        documents.MapGet("/{id:guid}/download-url", DownloadUrlAsync).WithName("DocumentsDownloadUrl")
            .Produces<DownloadLink>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);

        var admin = endpoints.MapGroup("/api/v1/admin/documents").WithTags("Documents").RequireAuthorization();
        admin.MapGet("", ListForReviewAsync).WithName("DocumentsListForReview")
            .Produces<DocumentListPage<ReviewItem>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        admin.MapPost("/{id:guid}/approve", ApproveAsync).WithName("DocumentsApprove").Produces<DocumentDetails>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(412).ProducesProblem(428);
        admin.MapPost("/{id:guid}/reject", RejectAsync).WithName("DocumentsReject").Accepts<RejectRequest>("application/json")
            .Produces<DocumentDetails>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(422).ProducesProblem(428);
        return endpoints;
    }

    private static async Task<IResult> UploadAsync(HttpContext context, DocumentCommands commands, CancellationToken ct)
    {
        if (!TryReadKey(context.Request, out string key))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxRequestBytes + 1;
        }

        var form = await ReadFormAsync(context.Request, ct);
        if (!form.IsSuccess)
        {
            return HttpProblems.FromError(context, form.Error);
        }

        var errors = new Dictionary<string, ImmutableArray<string>>();
        if (!Enum.TryParse<DocumentPurpose>(form.Value.Purpose, ignoreCase: false, out var purpose) ||
            !Enum.IsDefined(purpose) || form.Value.Purpose!.Any(char.IsDigit))
        {
            errors["purpose"] = ["Use DriverLicense, VehicleDocument, DeliveryEvidence or DisputeEvidence."];
        }

        if (!Guid.TryParseExact(form.Value.SubjectId, "D", out var subjectId) || subjectId == Guid.Empty)
        {
            errors["subjectId"] = ["Give the ID of the driver, vehicle or order."];
        }

        if (form.Value.Content is not { Length: > 0 })
        {
            errors["file"] = ["Attach one non-empty PDF, JPEG or PNG file."];
        }

        if (errors.Count > 0)
        {
            return HttpProblems.FromError(context, new(ErrorCodes.InvalidInput, Errors: errors.ToImmutableDictionary()));
        }

        if (DocumentFiles.Detect(form.Value.Content, form.Value.FileName, form.Value.ContentType) is not { } format)
        {
            return HttpProblems.FromError(context, new(ErrorCodes.UnsupportedMediaType));
        }

        var result = await commands.HandleAsync(new UploadDocument(purpose, subjectId, format, form.Value.Content!, key), ct);
        if (!result.IsSuccess)
        {
            return HttpProblems.FromError(context, result.Error);
        }

        context.Response.Headers.ETag = VersionETag.Format(result.Value.Version);
        return TypedResults.Created($"/api/v1/documents/{result.Value.Id}", result.Value);
    }

    private static async Task<IResult> DownloadUrlAsync(Guid id, HttpContext context, DocumentQueries queries,
        CancellationToken ct)
    {
        var result = await queries.HandleAsync(new GetDownloadLink(id), ct);
        context.Response.Headers.CacheControl = "no-store";
        return result.IsSuccess ? TypedResults.Ok(result.Value) : HttpProblems.FromError(context, result.Error);
    }

    private static async Task<IResult> ListMineAsync(HttpContext context, DocumentQueries queries, CancellationToken ct,
        int limit = 50, string? cursor = null)
    {
        if (!TryReadCursor(cursor, out var after))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var result = await queries.HandleAsync(new ListMyDocuments(after, limit), ct);
        return result.IsSuccess
            ? TypedResults.Ok(new DocumentListPage<DocumentDetails>(result.Value.Items, Cursor(result.Value.NextId)))
            : HttpProblems.FromError(context, result.Error);
    }

    private static async Task<IResult> ListForReviewAsync(HttpContext context, DocumentQueries queries,
        CancellationToken ct, int limit = 50, string? cursor = null)
    {
        if (!TryReadCursor(cursor, out var after))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var result = await queries.HandleAsync(new ListDocumentsForReview(after, limit), ct);
        return result.IsSuccess
            ? TypedResults.Ok(new DocumentListPage<ReviewItem>(result.Value.Items, Cursor(result.Value.NextId)))
            : HttpProblems.FromError(context, result.Error);
    }

    private static Task<IResult> ApproveAsync(Guid id, HttpContext context, DocumentCommands commands,
        CancellationToken ct) => DecideAsync(id, context, commands, true, null, ct);

    private static async Task<IResult> RejectAsync(Guid id, HttpContext context, DocumentCommands commands,
        CancellationToken ct)
    {
        var body = await JsonBody.ReadAsync<RejectRequest>(context.Request, WireJson.Options, ct, 4096);
        return body.IsSuccess
            ? await DecideAsync(id, context, commands, false, body.Value.Reason, ct)
            : HttpProblems.FromError(context, body.Error);
    }

    private static async Task<IResult> DecideAsync(Guid id, HttpContext context, DocumentCommands commands,
        bool approve, string? reason, CancellationToken ct)
    {
        if (!TryReadKey(context.Request, out string key))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var ifMatch = context.Request.Headers.IfMatch;
        var result = await commands.HandleAsync(new ReviewDocument(id, approve, reason,
            version => VersionETag.CheckIfMatch(ifMatch, version), key,
            WireJson.Sha256(new { id, approve, reason, ifMatch = ifMatch.ToString() })), ct);
        if (!result.IsSuccess)
        {
            return HttpProblems.FromError(context, result.Error);
        }

        context.Response.Headers.ETag = VersionETag.Format(result.Value.Version);
        return TypedResults.Ok(result.Value);
    }

    // Streams the multipart body and counts the bytes actually read: 413 beyond the limit,
    // whatever Content-Length says. Exactly one file part and the two text fields are accepted.
    internal static async Task<Result<UploadForm>> ReadFormAsync(HttpRequest request, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return Result<UploadForm>.Failure(new(ErrorCodes.UnsupportedMediaType));
        }

        if (request.ContentLength > MaxRequestBytes)
        {
            return Result<UploadForm>.Failure(new(ErrorCodes.PayloadTooLarge));
        }

        string boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value ?? string.Empty;
        if (boundary.Length is 0 or > 70)
        {
            return Result<UploadForm>.Failure(new(ErrorCodes.BadRequest));
        }

        var form = new UploadForm(null, null, null, null, null);
        var reader = new MultipartReader(boundary, request.Body) { HeadersLengthLimit = 8 * 1024 };
        try
        {
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                    !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
                {
                    return Result<UploadForm>.Failure(new(ErrorCodes.BadRequest));
                }

                string name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? string.Empty;
                switch (name)
                {
                    case "file" when form.Content is null && disposition.IsFileDisposition():
                        var content = await ReadLimitedAsync(section.Body, DocumentFiles.MaxBytes, ct);
                        if (content is null)
                        {
                            return Result<UploadForm>.Failure(new(ErrorCodes.PayloadTooLarge));
                        }

                        form = form with
                        {
                            Content = content,
                            FileName = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue
                                ? disposition.FileNameStar : disposition.FileName).Value,
                            ContentType = section.ContentType
                        };
                        break;
                    case "purpose" when form.Purpose is null:
                        form = form with { Purpose = await ReadTextAsync(section.Body, ct) };
                        break;
                    case "subjectId" when form.SubjectId is null:
                        form = form with { SubjectId = await ReadTextAsync(section.Body, ct) };
                        break;
                    default:
                        return Result<UploadForm>.Failure(new(ErrorCodes.BadRequest));
                }
            }
        }
        catch (IOException)
        {
            return Result<UploadForm>.Failure(new(ErrorCodes.BadRequest));
        }
        catch (InvalidDataException)
        {
            return Result<UploadForm>.Failure(new(ErrorCodes.BadRequest));
        }

        return Result<UploadForm>.Success(form);
    }

    private static async Task<byte[]?> ReadLimitedAsync(Stream body, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task<string?> ReadTextAsync(Stream body, CancellationToken ct)
    {
        var bytes = await ReadLimitedAsync(body, 64, ct);
        return bytes is null ? null : System.Text.Encoding.UTF8.GetString(bytes).Trim();
    }

    private static bool TryReadKey(HttpRequest request, out string key)
    {
        var values = request.Headers["Idempotency-Key"];
        key = values.ToString();
        return values.Count == 1 && key.Length is > 0 and <= 128 &&
            key.All(character => character is >= '!' and <= '~' and not ',');
    }

    private static bool TryReadCursor(string? cursor, out Guid? after)
    {
        after = null;
        if (cursor is null)
        {
            return true;
        }

        if (cursor.Length != 22)
        {
            return false;
        }

        try
        {
            after = new Guid(WebEncoders.Base64UrlDecode(cursor));
            return Cursor(after) == cursor;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string? Cursor(Guid? id) => id is { } value ? WebEncoders.Base64UrlEncode(value.ToByteArray()) : null;
}
