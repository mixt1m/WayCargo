using System.Collections.Immutable;
using System.Globalization;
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

public sealed record OrderStopRequest(Guid StopId, Guid? EvidenceId = null);
public sealed record OrderCancelRequest(string Reason);
public sealed record OrderPage<T>(ImmutableArray<T> Items, string? NextCursor);

public static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrders(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/orders").WithTags("Orders").RequireAuthorization();
        group.MapGet("/mine", List).WithName("OrdersMine").Produces<OrderPage<OrderView>>();
        group.MapGet("/{id:guid}", Get).WithName("OrderGet").Produces<OrderView>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        group.MapGet("/{id:guid}/history", History).WithName("OrderHistory").Produces<OrderPage<OrderHistoryEntry>>()
            .ProducesProblem(400).ProducesProblem(404);
        MapTransition(group, "cancel", OrderState.Cancelled).Accepts<OrderCancelRequest>("application/json");
        MapTransition(group, "loaded", OrderState.Loaded).Accepts<OrderStopRequest>("application/json");
        MapTransition(group, "in-transit", OrderState.InTransit);
        MapTransition(group, "delivered", OrderState.Delivered).Accepts<OrderStopRequest>("application/json");
        MapTransition(group, "close", OrderState.Closed);
        endpoints.MapGet("/api/v1/admin/orders", ListForAdministration).WithTags("Administration")
            .RequireAuthorization(policy => policy.RequireRole(nameof(BusinessRole.Administrator)))
            .WithName("AdminOrders").Produces<OrderPage<OrderView>>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        endpoints.MapGet("/api/v1/admin/orders/{id:guid}", GetForAdministration).WithTags("Administration")
            .RequireAuthorization(policy => policy.RequireRole(nameof(BusinessRole.Administrator)))
            .WithName("AdminOrder").Produces<AdminOrderView>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        return endpoints;
    }

    private static RouteHandlerBuilder MapTransition(RouteGroupBuilder group, string path, OrderState target) =>
        group.MapPost("/{id:guid}/" + path,
            (Guid id, HttpContext http, ICurrentActor actor, OrderLifecycle orders, CancellationToken ct) =>
                Move(id, target, http, actor, orders, ct))
            .WithName("Order_" + path).Produces<OrderAccessSnapshot>().ProducesProblem(400).ProducesProblem(401)
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(412)
            .ProducesProblem(413).ProducesProblem(415).ProducesProblem(422).ProducesProblem(428)
            .ProducesProblem(429).ProducesProblem(503);

    private static Task<IResult> Move(Guid id, OrderState target, HttpContext http, ICurrentActor actor,
        OrderLifecycle orders, CancellationToken ct) => ApplicationEndpoints.Guard(http, async () =>
    {
        var command = new MoveOrder(id, target);
        if (target == OrderState.Cancelled)
        {
            var body = await JsonBody.ReadAsync<OrderCancelRequest>(http.Request, WireJson.Options, ct, 4096);
            if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
            command = command with { Reason = body.Value.Reason };
        }
        else if (target is OrderState.Loaded or OrderState.Delivered)
        {
            var body = await JsonBody.ReadAsync<OrderStopRequest>(http.Request, WireJson.Options, ct, 4096);
            if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
            command = command with { StopId = body.Value.StopId, EvidenceId = body.Value.EvidenceId };
        }
        var match = http.Request.Headers.IfMatch;
        var request = ApplicationEndpoints.Request(http, actor, "order." + target,
            WireJson.Sha256(new { command, ifMatch = match.ToString() }));
        var result = await orders.MoveAsync(command, version => VersionETag.CheckIfMatch(match, version), request, ct);
        http.Response.Headers.ETag = VersionETag.Format(result.Version);
        return TypedResults.Ok(result);
    });

    private static Task<IResult> Get(Guid id, HttpContext http, OrderAccess orders, CancellationToken ct) =>
        ApplicationEndpoints.Guard(http, async () =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var result = await orders.DetailAsync(id, IsAdministrator(http), ct);
            http.Response.Headers.ETag = VersionETag.Format(result.Order.Version);
            return TypedResults.Ok(result);
        });

    private static Task<IResult> GetForAdministration(Guid id, HttpContext http, OrderAccess orders, CancellationToken ct) =>
        ApplicationEndpoints.Guard(http, async () =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            return TypedResults.Ok(await orders.DetailForAdministrationAsync(id, ct));
        });

    private static Task<IResult> List(HttpContext http, OrderAccess orders, CancellationToken ct) =>
        ListCore(http, orders.ListAsync, ct);

    private static Task<IResult> ListForAdministration(HttpContext http, OrderAccess orders, CancellationToken ct) =>
        ListCore(http, orders.ListForAdministrationAsync, ct);

    private static Task<IResult> ListCore(HttpContext http,
        Func<Guid?, int, CancellationToken, Task<ImmutableArray<OrderView>>> read, CancellationToken ct) =>
        ApplicationEndpoints.Guard(http, async () =>
        {
            var (limit, cursor) = Page(http);
            Guid? after = cursor is null ? null : Guid.TryParseExact(cursor, "D", out var id)
                ? id : throw new ContractFailure(ErrorCodes.BadRequest);
            var items = await read(after, limit + 1, ct);
            var next = items.Length > limit ? Encode(items[limit - 1].Order.Id.ToString("D")) : null;
            return TypedResults.Ok(new OrderPage<OrderView>([.. items.Take(limit)], next));
        });

    private static Task<IResult> History(Guid id, HttpContext http, OrderAccess orders, CancellationToken ct) =>
        ApplicationEndpoints.Guard(http, async () =>
        {
            var (limit, cursor) = Page(http);
            long after = 0;
            if (cursor is not null && (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out after) || after < 1))
                throw new ContractFailure(ErrorCodes.BadRequest);
            var items = await orders.HistoryAsync(id, after, limit + 1, IsAdministrator(http), ct);
            var next = items.Length > limit ? Encode(items[limit - 1].Version.ToString(CultureInfo.InvariantCulture)) : null;
            return TypedResults.Ok(new OrderPage<OrderHistoryEntry>([.. items.Take(limit)], next));
        });

    private static (int Limit, string? Cursor) Page(HttpContext http)
    {
        int limit = 50;
        if (http.Request.Query.TryGetValue("limit", out var text) &&
            (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100))
            throw new ContractFailure(ErrorCodes.BadRequest);
        var cursor = http.Request.Query["cursor"].ToString();
        if (cursor.Length == 0) return (limit, null);
        if (cursor.Length > 128) throw new ContractFailure(ErrorCodes.BadRequest);
        try { return (limit, Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(cursor))); }
        catch (FormatException) { throw new ContractFailure(ErrorCodes.BadRequest); }
    }

    private static string Encode(string value) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(value));
    private static bool IsAdministrator(HttpContext http) => http.User.IsInRole(nameof(BusinessRole.Administrator));
}
