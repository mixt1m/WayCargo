using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Notifications.Infrastructure;

namespace WayCargo.Notifications.Presentation;

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotifications(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/notifications").WithTags("Notifications").RequireAuthorization();
        group.MapGet("", List).WithName("NotificationsList").Produces<NotificationPage>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        group.MapPost("/{id:guid}/read", Mark).WithName("NotificationMarkRead").Produces<Notification>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(412).ProducesProblem(428);
        return endpoints;
    }

    private static Task<IResult> List(HttpContext http, ICurrentActor current, IActorReader actors,
        NotificationStore store, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        var owner = current.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
        await AuthorizeAsync(actors, owner, ReadMode.Snapshot, ct);
        var (limit, after) = TimestampCursor.Read(http.Request.Query);
        return TypedResults.Ok(await store.ListAsync(owner, limit, after, ct));
    });

    private static Task<IResult> Mark(Guid id, HttpContext http, ICurrentActor current, IActorReader actors,
        NotificationStore store, IIdempotentExecution commands, CancellationToken ct) =>
        VersionedRequest.HandleAsync(http, async () =>
        {
            var owner = current.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
            var key = new IdempotentRequest(owner, "notification.read", VersionedRequest.ReadKey(http.Request),
                WireJson.Sha256(new { id, match = http.Request.Headers.IfMatch.ToString() }));
            var result = await commands.RunAsync(key, token => AuthorizeAsync(actors, owner, ReadMode.ForUpdate, token),
                async token =>
                {
                    var item = await store.GetAsync(owner, id, token) ?? throw new ContractFailure(ErrorCodes.NotFound);
                    VersionedRequest.CheckVersion(http.Request, item.Version);
                    return item.ReadAt is null ? await store.MarkAsync(owner, item, token) : item;
                }, ct);
            http.Response.Headers.ETag = VersionETag.Format(result.Version);
            return TypedResults.Ok(result);
        });

    private static async Task AuthorizeAsync(IActorReader actors, Guid owner, ReadMode mode, CancellationToken ct)
    {
        if (await actors.GetAsync(owner, mode, ct) is not { Enabled: true, EmailConfirmed: true })
            throw new ContractFailure(ErrorCodes.Forbidden);
    }
}
