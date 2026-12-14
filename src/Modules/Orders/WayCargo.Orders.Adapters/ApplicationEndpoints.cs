using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Application;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Orders.Presentation;

public sealed record SubmitApplicationRequest(Guid? RecommendationId = null, Guid? PrimaryCalculationId = null,
    bool? AcceptFinishChange = null);
public sealed record RejectApplicationRequest(string Reason);
public sealed record ApplicationListPage(ApplicationView[] Items, string? NextCursor);

public static class ApplicationEndpoints
{
    public static IEndpointRouteBuilder MapTransportApplications(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/transport-applications").WithTags("Transport applications").RequireAuthorization();
        group.MapPost("", Submit).WithName("ApplicationSubmit").Accepts<SubmitApplicationRequest>("application/json")
            .Produces<ApplicationView>(201).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(413).ProducesProblem(415)
            .ProducesProblem(422).ProducesProblem(503);
        group.MapGet("/mine", (HttpContext http, ApplicationQueries queries, CancellationToken ct) => List(null, http, queries, ct))
            .WithName("ApplicationsMine").Produces<ApplicationListPage>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(422);
        endpoints.MapGet("/api/v1/cargo/{id:guid}/transport-applications",
            (Guid id, HttpContext http, ApplicationQueries queries, CancellationToken ct) => List(id, http, queries, ct))
            .RequireAuthorization().WithTags("Transport applications").WithName("CargoApplications").Produces<ApplicationListPage>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(422);
        group.MapGet("/{id:guid}", Get).WithName("ApplicationGet").Produces<ApplicationView>().ProducesProblem(404);
        foreach (var action in new[] { "approve", "withdraw", "reject" })
        {
            var selected = action;
            var endpoint = group.MapPost("/{id:guid}/" + action, (Guid id, HttpContext http, ApplicationCommands commands,
                ICurrentActor actor, CancellationToken ct) => Change(id, selected, http, commands, actor, ct))
                .WithName("Application_" + action).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
                .ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(428).ProducesProblem(503);
            if (action == "approve")
                endpoint.Produces<OrderAccessSnapshot>(201);
            else
                endpoint.Produces<ApplicationView>();
            if (action == "reject")
                endpoint.Accepts<RejectApplicationRequest>("application/json").ProducesProblem(413)
                    .ProducesProblem(415).ProducesProblem(422);
        }
        return endpoints;
    }

    private static Task<IResult> Submit(HttpContext http, ApplicationCommands commands, ICurrentActor actor, CancellationToken ct) =>
        Guard(http, async () =>
        {
            var body = await JsonBody.ReadAsync<SubmitApplicationRequest>(http.Request, WireJson.Options, ct, 4096);
            if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
            var (recommendationId, primaryCalculationId, acceptFinishChange) = body.Value;
            if (recommendationId.HasValue == primaryCalculationId.HasValue ||
                recommendationId == Guid.Empty || primaryCalculationId == Guid.Empty ||
                primaryCalculationId.HasValue && acceptFinishChange == true)
                return HttpProblems.FromError(http, new(ErrorCodes.InvalidInput));
            // Preserve the request hash for retries from existing v1 clients.
            if (recommendationId is { } recommendation)
            {
                var hash = acceptFinishChange == true
                    ? WireJson.Sha256(new { RecommendationId = recommendation, AcceptFinishChange = true })
                    : WireJson.Sha256(new { RecommendationId = recommendation });
                var key = Request(http, actor, "application.submit", hash);
                return Respond(http, await commands.SubmitAsync(recommendation, key, ct, acceptFinishChange == true), true);
            }
            var primaryKey = Request(http, actor, "application.submit", WireJson.Sha256(new { PrimaryCalculationId = primaryCalculationId }));
            return Respond(http, await commands.SubmitPrimaryAsync(primaryCalculationId!.Value, primaryKey, ct), true);
        });

    private static Task<IResult> Change(Guid id, string action, HttpContext http, ApplicationCommands commands,
        ICurrentActor actor, CancellationToken ct) => Guard(http, async () =>
        {
            string? reason = null;
            if (action == "reject")
            {
                var body = await JsonBody.ReadAsync<RejectApplicationRequest>(http.Request, WireJson.Options, ct, 4096);
                if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
                reason = body.Value.Reason;
                if (string.IsNullOrWhiteSpace(reason) || reason.Length > 1000)
                    return HttpProblems.FromError(http, new(ErrorCodes.InvalidInput));
            }
            var match = http.Request.Headers.IfMatch;
            var key = Request(http, actor, "application." + action, WireJson.Sha256(new { id, reason, ifMatch = match.ToString() }));
            var reply = action == "approve"
                ? await commands.ApproveAsync(id, version => VersionETag.CheckIfMatch(match, version), key, ct)
                : await commands.FinishAsync(id, action == "withdraw" ? ApplicationState.Withdrawn : ApplicationState.Rejected,
                    reason, version => VersionETag.CheckIfMatch(match, version), key, ct);
            return Respond(http, reply, false);
        });

    private static Task<IResult> Get(Guid id, HttpContext http, ApplicationQueries queries, CancellationToken ct) => Guard(http, async () =>
    {
        var item = await queries.GetAsync(id, ct);
        http.Response.Headers.ETag = VersionETag.Format(item.Version);
        return TypedResults.Ok(item);
    });

    private static Task<IResult> List(Guid? cargoId, HttpContext http, ApplicationQueries queries, CancellationToken ct) => Guard(http, async () =>
    {
        int limit = 50;
        if (http.Request.Query.TryGetValue("limit", out var rawLimit) && !int.TryParse(rawLimit, out limit))
            throw new ContractFailure(ErrorCodes.BadRequest);
        Guid? after = null;
        var cursor = http.Request.Query["cursor"].ToString();
        if (cursor.Length > 0)
        {
            if (cursor.Length > 128) throw new ContractFailure(ErrorCodes.BadRequest);
            try { after = Guid.ParseExact(Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(cursor)), "D"); }
            catch (FormatException) { throw new ContractFailure(ErrorCodes.BadRequest); }
        }
        var page = await queries.ListAsync(cargoId, after, limit, ct);
        return TypedResults.Ok(new ApplicationListPage([.. page.Items], page.NextId is { } id
            ? WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(id.ToString("D"))) : null));
    });

    internal static OrdersRequest Request(HttpContext http, ICurrentActor actor, string operation, string hash)
    {
        if (actor.UserId is not { } id) throw new ContractFailure(ErrorCodes.Unauthorized);
        var keys = http.Request.Headers["Idempotency-Key"];
        if (keys.Count != 1 || string.IsNullOrWhiteSpace(keys[0]) || keys[0]!.Length > 128)
            throw new ContractFailure(ErrorCodes.BadRequest);
        return new(id, operation, keys[0]!, hash);
    }

    private static IResult Respond(HttpContext http, OrdersReply reply, bool created)
    {
        if (reply.Error is { } error) return HttpProblems.FromError(http, error);
        if (reply.Order is { } order)
        {
            http.Response.Headers.ETag = VersionETag.Format(order.Version);
            return TypedResults.Created($"/api/v1/orders/{order.Id:D}", order);
        }
        var item = reply.Application!;
        http.Response.Headers.ETag = VersionETag.Format(item.Version);
        return created ? TypedResults.Created($"/api/v1/transport-applications/{item.Id:D}", item) : TypedResults.Ok(item);
    }

    internal static async Task<IResult> Guard(HttpContext http, Func<Task<IResult>> work)
    {
        http.Response.Headers.CacheControl = "no-store";
        try { return await work(); }
        catch (ContractFailure failure) { return HttpProblems.FromError(http, failure.ToError()); }
    }
}
