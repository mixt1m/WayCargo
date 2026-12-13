using System.Collections.Immutable;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;
using WayCargo.Reviews.Contracts.V1;

namespace WayCargo.Cargo.Presentation;

// The cargo form. A group without an ID is new; an existing group keeps its ID and its place IDs.
public sealed record CargoForm(string Title, CargoVisit Pickup, CargoVisit Delivery,
    ImmutableArray<CargoGroupForm> Groups, Money Price, string? Description = null)
{
    public CargoTerms ToTerms() => new(Title, Description, Pickup, Delivery, [.. Groups.Select(group => group.ToGroup())],
        Price);
}

public sealed record CargoGroupForm(int Quantity, string Shape, decimal MassKg,
    ImmutableArray<Orientation> AllowedOrientations, bool Stackable, bool UniformMass, bool ConstraintsKnown,
    ImmutableArray<string> Tags, ImmutableArray<string> IncompatibleTags, Guid? Id = null, SizeMm? Size = null,
    decimal? DeclaredVolumeM3 = null, decimal? MaxTopMassKg = null, Temperature? RequiredTemperature = null)
{
    public CargoGroup ToGroup() => new(Id ?? Guid.Empty, Quantity, Shape, Size, MassKg, DeclaredVolumeM3,
        AllowedOrientations.IsDefault ? [] : AllowedOrientations, Stackable, MaxTopMassKg, UniformMass,
        RequiredTemperature, Tags.IsDefault ? [] : Tags, IncompatibleTags.IsDefault ? [] : IncompatibleTags,
        ConstraintsKnown, []);

    public static CargoGroupForm From(CargoGroup group) => new(group.Quantity, group.Shape, group.MassKg,
        group.AllowedOrientations, group.Stackable, group.UniformMass, group.ConstraintsKnown, group.Tags,
        group.IncompatibleTags, group.Id, group.Size, group.DeclaredVolumeM3, group.MaxTopMassKg,
        group.RequiredTemperature);
}

public sealed record PublishRequest(DateTimeOffset? ExpiresAt = null);

public sealed record CargoListPage<T>(ImmutableArray<T> Items, string? NextCursor);
public sealed record PublishedCargoDetails(CargoCard Cargo, Place Pickup, Place Delivery, string? ShipperDisplayName,
    ReputationSummary ShipperReputation);
public sealed record ShipperReviewPage(IReadOnlyList<PublicReview> Items, string? NextCursor,
    long Count, decimal? Average);

public static class CargoEndpoints
{
    public const string CargoRoute = "CargoGet";
    private const string Json = "application/json";

    public static RouteGroupBuilder MapCargo(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/cargo").WithTags("Cargo").RequireAuthorization();
        group.MapPost("", CreateAsync).WithName("CargoCreate").Accepts<CargoForm>(Json).Produces<CargoDetails>(201)
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409)
            .ProducesProblem(413).ProducesProblem(415).ProducesProblem(422);
        group.MapGet("/mine", ListMineAsync).WithName("CargoListMine").Produces<CargoListPage<CargoDetails>>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        group.MapGet("/published", ListPublishedAsync).WithName("CargoListPublished")
            .Produces<CargoListPage<CargoCard>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        group.MapGet("/{id:guid}/published-details", GetPublishedDetailsAsync).WithName("CargoPublishedDetails")
            .Produces<PublishedCargoDetails>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        group.MapGet("/{id:guid}/published-details/reviews", GetShipperReviewsAsync).WithName("CargoShipperReviews")
            .Produces<ShipperReviewPage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        group.MapGet("/{id:guid}", GetAsync).WithName(CargoRoute).Produces<CargoDetails>().Produces<CargoCard>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        group.MapPatch("/{id:guid}", ReviseAsync).WithName("CargoRevise").Accepts<CargoForm>(Json)
            .Produces<CargoDetails>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(413)
            .ProducesProblem(415).ProducesProblem(422).ProducesProblem(428);
        group.MapPost("/{id:guid}/publish", PublishAsync).WithName("CargoPublish").Accepts<PublishRequest>(Json)
            .Produces<CargoDetails>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(422).ProducesProblem(428);
        group.MapPost("/{id:guid}/cancel", CancelAsync).WithName("CargoCancel").Produces<CargoDetails>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(412).ProducesProblem(428);
        return group;
    }

    private static async Task<IResult> CreateAsync(HttpContext context, CargoCommands commands, CancellationToken ct)
    {
        if (!TryReadKey(context.Request, out string key))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var form = await JsonBody.ReadAsync<CargoForm>(context.Request, WireJson.Options, ct);
        if (!form.IsSuccess)
        {
            return HttpProblems.FromError(context, form.Error);
        }

        var result = await commands.HandleAsync(new CreateCargo(form.Value.ToTerms(),
            new(key, WireJson.Sha256(form.Value))), ct);
        return Respond(context, result, details => TypedResults.CreatedAtRoute(details, CargoRoute, new { id = details.Id }));
    }

    private static async Task<IResult> ReviseAsync(Guid id, HttpContext context, CargoCommands commands,
        CancellationToken ct)
    {
        var body = await JsonBody.ReadAsync<JsonElement>(context.Request, WireJson.Options, ct);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var ifMatch = context.Request.Headers.IfMatch;
        var patch = ParsePatch(body.Value);
        if (patch is null)
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var result = await commands.HandleAsync(new ReviseCargo(id, version => VersionETag.CheckIfMatch(ifMatch, version),
            current => Result<CargoTerms>.Success(patch(current))), ct);
        return Respond(context, result, TypedResults.Ok);
    }

    private static async Task<IResult> PublishAsync(Guid id, HttpContext context, CargoCommands commands,
        CancellationToken ct)
    {
        if (!TryReadKey(context.Request, out string key))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        PublishRequest request = new();
        if (context.Request.ContentLength is > 0 || context.Request.ContentType is not null)
        {
            var body = await JsonBody.ReadAsync<PublishRequest>(context.Request, WireJson.Options, ct, 1024);
            if (!body.IsSuccess)
            {
                return HttpProblems.FromError(context, body.Error);
            }

            request = body.Value;
        }

        var ifMatch = context.Request.Headers.IfMatch;
        var result = await commands.HandleAsync(new PublishCargo(id,
            version => VersionETag.CheckIfMatch(ifMatch, version), request.ExpiresAt,
            new(key, WireJson.Sha256(new { id, ifMatch = ifMatch.ToString(), request.ExpiresAt }))), ct);
        return Respond(context, result, TypedResults.Ok);
    }

    private static async Task<IResult> CancelAsync(Guid id, HttpContext context, CargoCommands commands,
        CancellationToken ct)
    {
        if (!TryReadKey(context.Request, out string key))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var ifMatch = context.Request.Headers.IfMatch;
        var result = await commands.HandleAsync(new CancelCargo(id,
            version => VersionETag.CheckIfMatch(ifMatch, version),
            new(key, WireJson.Sha256(new { id, ifMatch = ifMatch.ToString() }))), ct);
        return Respond(context, result, TypedResults.Ok);
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext context, CargoQueries queries, CancellationToken ct)
    {
        var result = await queries.HandleAsync(new GetCargo(id), ct);
        if (!result.IsSuccess)
        {
            return HttpProblems.FromError(context, result.Error);
        }

        context.Response.Headers.ETag = VersionETag.Format(result.Value.Version);
        context.Response.Headers.CacheControl = "private, no-store";
        return result.Value.Owner is { } owner ? TypedResults.Ok(owner) : TypedResults.Ok(result.Value.Card!);
    }

    private static async Task<IResult> GetPublishedDetailsAsync(Guid id, HttpContext context, CargoQueries queries,
        IShipperReputationReader reputation, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var result = await queries.HandleAsync(new GetPublishedCargoDetails(id), ct);
        if (!result.IsSuccess)
        {
            return HttpProblems.FromError(context, result.Error);
        }

        var (cargo, pickup, delivery, shipperId, name) = result.Value;
        var summary = await reputation.GetSummaryAsync(shipperId, ct);
        context.Response.Headers.ETag = VersionETag.Format(cargo.Version);
        return TypedResults.Ok(new PublishedCargoDetails(cargo, pickup, delivery, name, summary));
    }

    private static Task<IResult> GetShipperReviewsAsync(Guid id, HttpContext context, CargoQueries queries,
        IShipperReputationReader reputation, CancellationToken ct) => VersionedRequest.HandleAsync(context, async () =>
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var (limit, after) = TimestampCursor.Read(context.Request.Query);
        var result = await queries.GetPublishedShipperAsync(id, ct);
        if (!result.IsSuccess) return HttpProblems.FromError(context, result.Error);

        var page = await reputation.GetPageAsync(result.Value, limit, after is null ? null : new(after.At, after.Id), ct);
        return TypedResults.Ok(new ShipperReviewPage(page.Items,
            page.Next is { } next ? new TimestampCursor(next.CreatedAt, next.Id).Encode() : null,
            page.Summary.Count, page.Summary.Average));
    });

    private static async Task<IResult> ListMineAsync(HttpContext context, CargoQueries queries, CancellationToken ct,
        CargoState? state = null, int limit = 50, string? cursor = null)
    {
        if (!TryReadCursor(cursor, out var after))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var result = await queries.HandleAsync(new ListMyCargo(state, after, limit), ct);
        context.Response.Headers.CacheControl = "private, no-store";
        return result.IsSuccess
            ? TypedResults.Ok(new CargoListPage<CargoDetails>(result.Value.Items, Cursor(result.Value.NextId)))
            : HttpProblems.FromError(context, result.Error);
    }

    private static async Task<IResult> ListPublishedAsync(HttpContext context, CargoQueries queries,
        CancellationToken ct, int limit = 50, string? cursor = null)
    {
        if (!TryReadCursor(cursor, out var after))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var result = await queries.HandleAsync(new ListPublishedCargo(after, limit), ct);
        return result.IsSuccess
            ? TypedResults.Ok(new CargoListPage<CargoCard>(result.Value.Items, Cursor(result.Value.NextId)))
            : HttpProblems.FromError(context, result.Error);
    }

    // Each present top-level member replaces that part of the form; anything unknown is a malformed request.
    internal static Func<CargoTerms, CargoTerms>? ParsePatch(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var changes = new List<Func<CargoTerms, CargoTerms>>();
        try
        {
            foreach (var member in body.EnumerateObject())
            {
                Func<CargoTerms, CargoTerms>? change = member.Name switch
                {
                    "title" => Value<string>(member) is { } title ? terms => terms with { Title = title } : null,
                    "description" => Description(member),
                    "pickup" => Value<CargoVisit>(member) is { } pickup ? terms => terms with { Pickup = pickup } : null,
                    "delivery" => Value<CargoVisit>(member) is { } delivery
                        ? terms => terms with { Delivery = delivery }
                        : null,
                    "price" => Value<Money>(member) is { } price ? terms => terms with { Price = price } : null,
                    "groups" => Value<ImmutableArray<CargoGroupForm>>(member) is { IsDefault: false } groups
                        ? terms => terms with { Groups = [.. groups.Select(group => group.ToGroup())] }
                        : null,
                    _ => null
                };
                if (change is null)
                {
                    return null;
                }

                changes.Add(change);
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return changes.Count == 0 ? null : terms => changes.Aggregate(terms, (current, change) => change(current));

        static Func<CargoTerms, CargoTerms>? Description(JsonProperty member) => member.Value.ValueKind switch
        {
            JsonValueKind.Null => terms => terms with { Description = null },
            JsonValueKind.String => terms => terms with { Description = member.Value.GetString() },
            _ => null
        };
    }

    private static T? Value<T>(JsonProperty member) =>
        member.Value.ValueKind == JsonValueKind.Null ? default : member.Value.Deserialize<T>(WireJson.Options);

    private static IResult Respond(HttpContext context, Result<CargoDetails> result, Func<CargoDetails, IResult> success)
    {
        if (!result.IsSuccess)
        {
            return HttpProblems.FromError(context, result.Error);
        }

        context.Response.Headers.ETag = VersionETag.Format(result.Value.Version);
        context.Response.Headers.CacheControl = "private, no-store";
        return success(result.Value);
    }

    private static bool TryReadKey(HttpRequest request, out string key)
    {
        var values = request.Headers["Idempotency-Key"];
        key = values.ToString();
        return values.Count == 1 && key.Length is > 0 and <= 128 &&
            key.All(character => character is >= '!' and <= '~' and not ',');
    }

    internal static bool TryReadCursor(string? cursor, out Guid? after)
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

    internal static string? Cursor(Guid? id) => id is { } value ? WebEncoders.Base64UrlEncode(value.ToByteArray()) : null;
}
