using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Reviews.Application;
using WayCargo.Reviews.Contracts.V1;
using WayCargo.Reviews.Infrastructure;

namespace WayCargo.Reviews.Presentation;

public sealed record ReviewRequest(int Rating, string? Comment = null);

public static class ReviewEndpoints
{
    public static IEndpointRouteBuilder MapReviews(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1").WithTags("Reviews");
        group.MapPost("/orders/{id:guid}/review", Create).RequireAuthorization().WithName("ReviewCreate")
            .Accepts<ReviewRequest>("application/json").Produces<ReviewReceipt>(201)
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(413).ProducesProblem(415).ProducesProblem(422);
        group.MapGet("/orders/{id:guid}/review", Own).RequireAuthorization().WithName("ReviewOwn")
            .Produces<OwnReview>().Produces(204).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        group.MapGet("/drivers/{id:guid}/reviews", List).AllowAnonymous().WithName("DriverReviews")
            .Produces<ReviewPage>().ProducesProblem(400);
        group.MapGet("/drivers/{id:guid}/reviews/{reviewId:guid}", Get).AllowAnonymous().WithName("DriverReview")
            .Produces<PublicReview>().ProducesProblem(404);
        ReviewModeration.Map(group);
        return endpoints;
    }

    private static Task<IResult> Create(Guid id, HttpContext http, ICurrentActor current,
        ReviewCommands commands, CancellationToken ct) =>
        VersionedRequest.HandleAsync(http, async () =>
        {
            var actor = current.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
            var body = await JsonBody.ReadAsync<ReviewRequest>(http.Request, WireJson.Options, ct, 16384);
            if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
            var request = body.Value;
            var key = new IdempotentRequest(actor, "review.create", VersionedRequest.ReadKey(http.Request),
                WireJson.Sha256(new { id, request }));
            var result = await commands.CreateAsync(id, request.Rating, request.Comment, key, ct);
            http.Response.Headers.ETag = VersionETag.Format(result.Version);
            string location = result.RecipientRole == ReviewRecipientRole.Driver
                ? $"/api/v1/drivers/{result.RecipientId:D}/reviews/{result.Id:D}"
                : $"/api/v1/orders/{id:D}/review";
            return TypedResults.Created(location, result);
        });

    private static Task<IResult> Own(Guid id, HttpContext http, ICurrentActor current, IActorReader actors,
        IOrderReadService orders, ReviewStore reviews, CancellationToken ct) =>
        VersionedRequest.HandleAsync(http, async () =>
        {
            var actor = current.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
            http.Response.Headers.CacheControl = "private, no-store";
            if (await actors.GetAsync(actor, ReadMode.Snapshot, ct) is not { Enabled: true, EmailConfirmed: true } user)
                throw new ContractFailure(ErrorCodes.Forbidden);
            var parties = ReviewRules.Resolve(await orders.GetAsync(id, ReadMode.Snapshot, ct), user);
            return await reviews.GetOwnAsync(id, parties, ct) is { } review
                ? (IResult)TypedResults.Ok(review)
                : TypedResults.NoContent();
        });

    private static Task<IResult> List(Guid id, HttpContext http, ReviewStore reviews, CancellationToken ct) =>
        VersionedRequest.HandleAsync(http, async () =>
        {
            var (limit, after) = TimestampCursor.Read(http.Request.Query);
            var page = await reviews.ListAsync(id, ReviewRecipientRole.Driver, limit,
                after is null ? null : new(after.At, after.Id), ct);
            return TypedResults.Ok(new ReviewPage(page.Items,
                page.Next is { } next ? new TimestampCursor(next.CreatedAt, next.Id).Encode() : null,
                page.Summary.Count, page.Summary.Average));
        });

    private static Task<IResult> Get(Guid id, Guid reviewId, HttpContext http, ReviewStore reviews,
        CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        var review = await reviews.GetAsync(id, reviewId, ct) ?? throw new ContractFailure(ErrorCodes.NotFound);
        return TypedResults.Ok(review);
    });
}
