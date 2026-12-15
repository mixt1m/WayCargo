using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Reviews.Contracts.V1;
using WayCargo.Reviews.Infrastructure;

namespace WayCargo.Reviews.Presentation;

public sealed record ModerateReviewRequest(bool? Hidden, string Reason);

public static class ReviewModeration
{
    internal static void Map(RouteGroupBuilder group)
    {
        var admin = group.MapGroup("/admin/reviews")
            .RequireAuthorization(policy => policy.RequireRole(nameof(BusinessRole.Administrator)));
        admin.MapGet("", List).WithName("AdminReviews").Produces<AdminReviewPage>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        admin.MapGet("/{id:guid}", Get).WithName("AdminReview").Produces<ReviewModerationResult>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        admin.MapPost("/{id:guid}/moderate", Moderate)
            .WithName("AdminModerateReview").Accepts<ModerateReviewRequest>("application/json")
            .Produces<ReviewModerationResult>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(413)
            .ProducesProblem(415).ProducesProblem(422).ProducesProblem(428);
    }

    private static Task<IResult> List(HttpContext http, ICurrentActor current, IActorReader actors, IContactReader contacts,
        ReviewStore reviews, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        Guid actor = current.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
        await RequireAdministratorAsync(actors, actor, ReadMode.Snapshot, ct);
        var (limit, after) = TimestampCursor.Read(http.Request.Query);
        var page = await reviews.ListForAdministrationAsync(limit, after, ct);
        Dictionary<Guid, string?> names = [];
        foreach (Guid user in page.Items.Select(item => item.AuthorId).Union(page.Items.Select(item => item.RecipientId)))
            names[user] = (await contacts.GetAsync(user, ct))?.DisplayName;
        return TypedResults.Ok(page with { Items = [.. page.Items.Select(item => item with
        {
            DriverName = names[item.DriverId],
            AuthorName = names[item.AuthorId],
            RecipientName = names[item.RecipientId]
        })] });
    });

    private static Task<IResult> Get(Guid id, HttpContext http, ICurrentActor current, IActorReader actors,
        ReviewStore reviews, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        Guid actor = current.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
        await RequireAdministratorAsync(actors, actor, ReadMode.Snapshot, ct);
        var result = await reviews.GetModerationAsync(id, false, ct);
        http.Response.Headers.ETag = VersionETag.Format(result.Version);
        return TypedResults.Ok(result);
    });

    private static Task<IResult> Moderate(Guid id, HttpContext http, ICurrentActor current, IActorReader actors,
        IIdempotentExecution commands, ReviewStore reviews, IAdministrativeAuditWriter audit, PostgresOutbox outbox,
        PostgresUnitOfWork unitOfWork, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        Guid actor = current.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
        var body = await JsonBody.ReadAsync<ModerateReviewRequest>(http.Request, WireJson.Options, ct, 8192);
        if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
        var request = body.Value;
        if (request.Hidden is not { } hidden || string.IsNullOrWhiteSpace(request.Reason) ||
            request.Reason.Length > 1000 || request.Reason.Contains('\0'))
            throw new ContractFailure(ErrorCodes.InvalidInput);

        var key = new IdempotentRequest(actor, "review.moderate", VersionedRequest.ReadKey(http.Request),
            WireJson.Sha256(new { id, request, match = http.Request.Headers.IfMatch.ToString() }));
        var result = await commands.RunAsync(key,
            token => RequireAdministratorAsync(actors, actor, ReadMode.ForUpdate, token), async token =>
        {
            var review = await reviews.ModerateAsync(id, hidden, version => VersionedRequest.CheckVersion(http.Request, version), token);
            var now = await unitOfWork.DatabaseNowAsync(token);
            var correlation = Guid.CreateVersion7();
            await audit.AppendAsync(new(actor, hidden ? "review.hidden" : "review.restored", id, request.Reason.Trim(),
                correlation, now), token);
            await outbox.AppendAsync(new IntegrationEvent<ReviewModerated>(Guid.CreateVersion7(), ReviewsEventTypes.Moderated,
                1, id, review.Version, now, correlation, correlation, new(id, review.OrderId)), token);
            return review;
        }, ct);
        http.Response.Headers.ETag = VersionETag.Format(result.Version);
        return TypedResults.Ok(result);
    });

    private static async Task RequireAdministratorAsync(IActorReader actors, Guid actor, ReadMode mode, CancellationToken ct)
    {
        if (await actors.GetAsync(actor, mode, ct) is not { Enabled: true, EmailConfirmed: true } user ||
            !user.Roles.Contains(BusinessRole.Administrator))
            throw new ContractFailure(ErrorCodes.Forbidden);
    }
}
