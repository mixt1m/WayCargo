using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using WayCargo.Administration.Application;
using WayCargo.Administration.Infrastructure;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Administration.Presentation;

public sealed record OpenDisputeRequest(string Reason, Guid[]? EvidenceIds = null);
public sealed record ResolveDisputeRequest(string Resolution);

// Only an administrator gets the contacts of both participants.
public sealed record DisputeCase(Dispute Dispute, AdministrativeContact? Shipper, AdministrativeContact? Driver);

public static class AdministrationEndpoints
{
    public static IEndpointRouteBuilder MapAdministration(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1").WithTags("Disputes").RequireAuthorization();
        Mutation(group.MapPost("/orders/{id:guid}/disputes", Open).WithName("OpenDispute")
            .Accepts<OpenDisputeRequest>("application/json").Produces<Dispute>(201));
        group.MapGet("/disputes/{id:guid}", Get).WithName("DisputeGet").Produces<Dispute>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);

        group.MapGet("/orders/{id:guid}/disputes", ListForOrder).WithName("OrderDisputes").Produces<IReadOnlyList<Dispute>>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);

        var admin = endpoints.MapGroup("/api/v1/admin").WithTags("Administration")
            .RequireAuthorization(policy => policy.RequireRole(nameof(BusinessRole.Administrator)));
        Mutation(admin.MapPost("/disputes/{id:guid}/resolve", Resolve).WithName("ResolveDispute")
            .Accepts<ResolveDisputeRequest>("application/json").Produces<Dispute>());
        admin.MapGet("/disputes", List).WithName("AdminDisputes").Produces<AdministrativePage<Dispute>>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        admin.MapGet("/disputes/{id:guid}", Case).WithName("AdminDispute").Produces<DisputeCase>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        admin.MapGet("/audit", Audit).WithName("AdministrativeAudit").Produces<AdministrativePage<AdministrativeAudit>>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        return endpoints;
    }

    private static void Mutation(RouteHandlerBuilder route) => route.ProducesProblem(400).ProducesProblem(401)
        .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(412)
        .ProducesProblem(413).ProducesProblem(415).ProducesProblem(422).ProducesProblem(428);

    private static Task<IResult> Open(Guid id, HttpContext http, ICurrentActor actor, DisputeCommands commands,
        CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        var body = await JsonBody.ReadAsync<OpenDisputeRequest>(http.Request, WireJson.Options, ct, 16384);
        if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
        var request = body.Value;
        var evidence = DisputeRules.EvidenceIds(request.EvidenceIds);
        var key = Key(http, actor, "dispute.open", id, request with { EvidenceIds = evidence });
        var dispute = await commands.OpenAsync(id, request.Reason, evidence, key,
            version => VersionedRequest.CheckVersion(http.Request, version), ct);
        http.Response.Headers.ETag = VersionETag.Format(dispute.Version);
        return TypedResults.Created($"/api/v1/disputes/{dispute.Id:D}", dispute);
    });

    private static Task<IResult> Resolve(Guid id, HttpContext http, ICurrentActor actor, DisputeCommands commands,
        CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        var body = await JsonBody.ReadAsync<ResolveDisputeRequest>(http.Request, WireJson.Options, ct, 8192);
        if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
        var dispute = await commands.ResolveAsync(id, body.Value.Resolution, Key(http, actor, "dispute.resolve", id, body.Value),
            version => VersionedRequest.CheckVersion(http.Request, version), ct);
        http.Response.Headers.ETag = VersionETag.Format(dispute.Version);
        return TypedResults.Ok(dispute);
    });

    private static Task<IResult> Get(Guid id, HttpContext http, ICurrentActor current, DisputeCommands commands,
        AdministrationStore store, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        var actor = await commands.RequireActorAsync(UserId(current), false, ReadMode.Snapshot, ct);
        var dispute = await store.GetAsync(id, false, ct);
        if (dispute is null || !DisputeRules.IsParticipant(actor, dispute.ShipperId, dispute.DriverId) &&
            !(http.User.IsInRole(nameof(BusinessRole.Administrator)) && actor.Roles.Contains(BusinessRole.Administrator)))
            throw new ContractFailure(ErrorCodes.NotFound);
        http.Response.Headers.ETag = VersionETag.Format(dispute.Version);
        return TypedResults.Ok(dispute);
    });

    private static Task<IResult> ListForOrder(Guid id, HttpContext http, ICurrentActor current, DisputeCommands commands,
        IOrderReadService orders, AdministrationStore store, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        var actor = await commands.RequireActorAsync(UserId(current), false, ReadMode.Snapshot, ct);
        var order = await orders.GetAsync(id, ReadMode.Snapshot, ct);
        if (order is null || !DisputeRules.IsParticipant(actor, order.ShipperId, order.DriverId) &&
            !(http.User.IsInRole(nameof(BusinessRole.Administrator)) && actor.Roles.Contains(BusinessRole.Administrator)))
            throw new ContractFailure(ErrorCodes.NotFound);
        return TypedResults.Ok(await store.ListForOrderAsync(id, 20, ct));
    });

    private static Task<IResult> Case(Guid id, HttpContext http, ICurrentActor current, DisputeCommands commands,
        IContactReader contacts, AdministrationStore store, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        await commands.RequireActorAsync(UserId(current), true, ReadMode.Snapshot, ct);
        var dispute = await store.GetAsync(id, false, ct) ?? throw new ContractFailure(ErrorCodes.NotFound);
        http.Response.Headers.ETag = VersionETag.Format(dispute.Version);
        http.Response.Headers.CacheControl = "private, no-store";
        return TypedResults.Ok(new DisputeCase(dispute,
            AdministrativeContact.From(await contacts.GetAsync(dispute.ShipperId, ct)),
            AdministrativeContact.From(await contacts.GetAsync(dispute.DriverId, ct))));
    });

    private static Task<IResult> List(HttpContext http, ICurrentActor current, DisputeCommands commands,
        AdministrationStore store, CancellationToken ct, bool open = false) => VersionedRequest.HandleAsync(http, async () =>
    {
        await commands.RequireActorAsync(UserId(current), true, ReadMode.Snapshot, ct);
        var (limit, after) = TimestampCursor.Read(http.Request.Query);
        return TypedResults.Ok(await store.ListAsync(open, limit, after, ct));
    });

    private static Task<IResult> Audit(HttpContext http, ICurrentActor current, DisputeCommands commands,
        IContactReader contacts, AdministrationStore store, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        await commands.RequireActorAsync(UserId(current), true, ReadMode.Snapshot, ct);
        var (limit, after) = TimestampCursor.Read(http.Request.Query);
        var page = await store.ListAuditAsync(limit, after, ct);
        Dictionary<Guid, string?> names = [];
        List<AdministrativeAudit> items = [];
        foreach (var item in page.Items)
        {
            items.Add(item with
            {
                ActorName = await NameAsync(item.ActorId),
                UserName = item.Operation.StartsWith("user.", StringComparison.Ordinal) ? await NameAsync(item.ResourceId) : null
            });
        }
        return TypedResults.Ok(page with { Items = items });

        async Task<string?> NameAsync(Guid id)
        {
            if (!names.TryGetValue(id, out var name))
                names[id] = name = (await contacts.GetAsync(id, ct))?.DisplayName;
            return name;
        }
    });

    private static IdempotentRequest Key<T>(HttpContext http, ICurrentActor actor, string operation, Guid id, T request) =>
        new(UserId(actor), operation, VersionedRequest.ReadKey(http.Request),
            WireJson.Sha256(new { id, request, match = http.Request.Headers.IfMatch.ToString() }));

    private static Guid UserId(ICurrentActor actor) =>
        actor.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
}
