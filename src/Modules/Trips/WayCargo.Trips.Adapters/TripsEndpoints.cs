using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Trips.Application;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Presentation;

public sealed record ReplanTrip(OperationalBase? Base = null);
public sealed record ChangeTripSearchRadius(int SearchRadiusKm);
public sealed record TripPage(IReadOnlyList<TripListItem> Items, string? NextCursor);

public static class TripsEndpoints
{
    private const int MaxBodyBytes = 128 * 1024;

    public static RouteGroupBuilder MapTrips(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/trips").WithTags("Trips").RequireAuthorization();
        group.AddEndpointFilter(async (invocation, next) =>
        {
            invocation.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(invocation);
        });
        Command(group.MapPost("", (HttpContext http, TripCommands commands, CancellationToken ct) =>
            ExecuteAsync(http, commands, TripAction.Create, null, null, ct)), "TripsCreate", 201)
            .WithMetadata(new TripsHttpContract(Idempotency: true, Create: true, Example: """
                {"vehicleId":"019ac811-eeee-7000-8000-000000000001","departure":"2026-12-09T10:00:00Z",
                 "latestEnd":"2026-12-09T14:00:00Z","searchRadiusKm":25,"unavailable":[],"stops":[
                 {"id":null,"kind":"Start","visit":{"place":{"location":{"latitude":55,"longitude":37},
                 "displayAddress":"Точка отправления","timeZoneId":"Europe/Moscow"},
                 "window":{"start":"2026-12-09T10:00:00Z","end":"2026-12-09T14:00:00Z"},"serviceSeconds":"0"}},
                 {"id":null,"kind":"End","visit":{"place":{"location":{"latitude":56,"longitude":38},
                 "displayAddress":"Точка назначения","timeZoneId":"Europe/Moscow"},
                 "window":{"start":"2026-12-09T10:00:00Z","end":"2026-12-09T14:00:00Z"},"serviceSeconds":"0"}}]}
                """))
            .Accepts<TripInput>("application/json");
        Command(group.MapPatch("/{id:guid}", (Guid id, HttpContext http, TripCommands commands, CancellationToken ct) =>
            ExecuteAsync(http, commands, TripAction.Edit, id, null, ct)), "TripsEdit")
            .WithMetadata(new TripsHttpContract(IfMatch: true))
            .Accepts<TripInput>("application/json");
        Command(group.MapPatch("/{id:guid}/search-radius",
            (Guid id, HttpContext http, TripCommands commands, CancellationToken ct) =>
                ExecuteAsync(http, commands, TripAction.ChangeSearchRadius, id, null, ct)), "TripsChangeSearchRadius")
            .WithMetadata(new TripsHttpContract(IfMatch: true, Example: """{"searchRadiusKm":100}"""))
            .Accepts<ChangeTripSearchRadius>("application/json");
        group.MapGet("/mine", ListAsync).WithName("TripsMine").Produces<TripPage>()
            .WithMetadata(new TripsHttpContract(ETag: false))
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        group.MapGet("/{id:guid}", GetAsync).WithName("TripsGet").Produces<Trip>()
            .WithMetadata(new TripsHttpContract())
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);

        AddTransition("plan", TripAction.Plan);
        AddTransition("activate", TripAction.Activate);
        AddTransition("replan", TripAction.Replan).Accepts<ReplanTrip>("application/json");
        AddTransition("finish", TripAction.Finish);
        AddTransition("finish-early", TripAction.FinishEarly)
            .WithSummary("Finish an active trip early")
            .WithDescription("Completes an active trip with no onboard cargo or outstanding order operations. " +
                "The route and stop records are preserved. Conflict codes include TripCargoOnboard and TripOrdersOutstanding.");
        AddTransition("cancel", TripAction.Cancel);
        Command(group.MapPost("/{id:guid}/stops/{stopId:guid}/complete",
            (Guid id, Guid stopId, HttpContext http, TripCommands commands, CancellationToken ct) =>
                ExecuteAsync(http, commands, TripAction.CompleteStop, id, stopId, ct)), "TripsCompleteStop")
            .WithMetadata(new TripsHttpContract(IfMatch: true, Idempotency: true));
        return group;

        RouteHandlerBuilder AddTransition(string path, TripAction action) =>
            Command(group.MapPost($"/{{id:guid}}/{path}",
                (Guid id, HttpContext http, TripCommands commands, CancellationToken ct) =>
                    ExecuteAsync(http, commands, action, id, null, ct)), $"Trips{action}")
                .WithMetadata(new TripsHttpContract(IfMatch: true, Idempotency: true));
    }

    private static RouteHandlerBuilder Command(RouteHandlerBuilder route, string name, int status = 200) =>
        route.WithName(name).Produces<Trip>(status).ProducesProblem(400).ProducesProblem(401)
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(412)
            .ProducesProblem(413).ProducesProblem(415).ProducesProblem(422).ProducesProblem(428)
            .ProducesProblem(429).ProducesProblem(503);

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, TripQueries queries, CancellationToken ct)
    {
        try
        {
            var trip = await queries.GetAsync(id, ct);
            http.Response.Headers.ETag = VersionETag.Format(trip.Version);
            return TypedResults.Ok(trip);
        }
        catch (ContractFailure failure)
        {
            return HttpProblems.FromError(http, failure.ToError());
        }
    }

    private static async Task<IResult> ListAsync(HttpContext http, TripQueries queries, CancellationToken ct,
        int limit = 50, string? cursor = null)
    {
        try
        {
            var trips = await queries.ListAsync(DecodeCursor(cursor), limit, ct);
            var next = trips.Length > limit ? WebEncoders.Base64UrlEncode(trips[limit - 1].Id.ToByteArray()) : null;
            return TypedResults.Ok(new TripPage(trips.Take(limit).ToArray(), next));
        }
        catch (ContractFailure failure)
        {
            return HttpProblems.FromError(http, failure.ToError());
        }
    }

    private static async Task<IResult> ExecuteAsync(HttpContext http, TripCommands commands,
        TripAction action, Guid? id, Guid? stopId, CancellationToken ct)
    {
        try
        {
            string? key = null;
            if (action is not (TripAction.Edit or TripAction.ChangeSearchRadius))
            {
                var values = http.Request.Headers["Idempotency-Key"];
                key = values.ToString();
                if (values.Count != 1 || key.Length is < 1 or > 128 ||
                    key.Any(character => character is < '!' or > '~' or ','))
                {
                    throw new ContractFailure(ErrorCodes.BadRequest);
                }
            }

            var ifMatch = http.Request.Headers.IfMatch;
            if (id.HasValue && ifMatch.Count == 0)
            {
                throw new ContractFailure(ErrorCodes.PreconditionRequired);
            }

            TripInput? input = null;
            int? searchRadiusKm = null;
            OperationalBase? operationalBase = null;
            if (action is TripAction.Create or TripAction.Edit)
            {
                input = await ReadAsync<TripInput>(http.Request, ct);
            }
            else if (action == TripAction.ChangeSearchRadius)
            {
                searchRadiusKm = (await ReadAsync<ChangeTripSearchRadius>(http.Request, ct))!.SearchRadiusKm;
            }
            else if (action == TripAction.Replan && (http.Request.ContentLength != 0 || http.Request.HasJsonContentType()))
            {
                var body = await ReadAsync<ReplanTrip>(http.Request, ct, allowEmpty: true);
                operationalBase = body?.Base;
            }

            var result = await commands.HandleAsync(new(action, id, key, ifMatch.ToString(),
                version => VersionETag.CheckIfMatch(ifMatch, version), input, operationalBase, stopId, searchRadiusKm), ct);
            http.Response.Headers.ETag = VersionETag.Format(result.Version);
            return action == TripAction.Create
                ? TypedResults.CreatedAtRoute(result, "TripsGet", new { id = result.Id })
                : TypedResults.Ok(result);
        }
        catch (ContractFailure failure)
        {
            return HttpProblems.FromError(http, failure.ToError());
        }
    }

    private static async Task<T?> ReadAsync<T>(HttpRequest request, CancellationToken ct, bool allowEmpty = false)
        where T : class
    {
        if (allowEmpty && request.ContentLength == 0)
        {
            return null;
        }

        if (!request.HasJsonContentType())
        {
            throw new ContractFailure(ErrorCodes.UnsupportedMediaType);
        }

        if (request.ContentLength > MaxBodyBytes)
        {
            throw new ContractFailure(ErrorCodes.PayloadTooLarge);
        }

        var bytes = new byte[MaxBodyBytes + 1];
        var count = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        if (count == 0 && allowEmpty)
        {
            return null;
        }
        if (count > MaxBodyBytes)
        {
            throw new ContractFailure(ErrorCodes.PayloadTooLarge);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(bytes.AsSpan(0, count), WireJson.Options) ??
                throw new ContractFailure(ErrorCodes.BadRequest);
        }
        catch (JsonException)
        {
            throw new ContractFailure(ErrorCodes.BadRequest);
        }
    }

    private static Guid? DecodeCursor(string? cursor)
    {
        if (cursor is null)
        {
            return null;
        }

        try
        {
            if (cursor.Length == 22)
            {
                var bytes = WebEncoders.Base64UrlDecode(cursor);
                if (bytes.Length == 16 && WebEncoders.Base64UrlEncode(bytes) == cursor)
                {
                    return new Guid(bytes);
                }
            }
        }
        catch (FormatException)
        {
            // Invalid cursor is a request error.
        }

        throw new ContractFailure(ErrorCodes.BadRequest);
    }
}
