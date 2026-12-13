using System.Collections.Immutable;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Matching.Infrastructure;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Presentation;

public sealed record StopEstimate(StopKind Kind, DateTimeOffset Arrival, DateTimeOffset Departure, Window Window, string Zone);
public sealed record RecommendationView(Guid Id, Guid CargoId, DateTimeOffset ValidUntil, Money Revenue,
    Economics Economics, long AdditionalMeters, long DrivingSeconds, long TotalSeconds, decimal MinimumKg,
    decimal MinimumM3, ImmutableArray<string> Warnings, GeoJsonMultiLineString Route, ImmutableArray<StopEstimate> Stops,
    long? CargoVersion = null)
{
    internal static RecommendationView From(RecommendationSnapshot r) => new(r.Id, r.Terms.CargoId, r.ValidUntil,
        r.Terms.Price, r.Economics, r.AdditionalMeters, r.AdditionalDrivingSeconds, r.AdditionalTotalSeconds,
        r.ProposedRoute.Capacity.Min(c => c.RemainingKg), r.ProposedRoute.Capacity.Min(c => c.RemainingM3), r.Warnings,
        GeoJsonMultiLineString.FromLines([.. r.ProposedRoute.Route.Lines.Select(line =>
            line.Select(p => new Point(Math.Round(p.Latitude, 1), Math.Round(p.Longitude, 1))).ToImmutableArray())]),
        [.. r.ProposedRoute.Stops.Select(s => new StopEstimate(s.Stop.Kind, s.Arrival, s.Departure, s.Stop.Visit.Window, s.Stop.Visit.Place.TimeZoneId))],
        r.Inputs.CargoVersion);
}

public sealed record RecommendationsPage(RecommendationSummary[] Items, string? NextCursor);

public static class MatchingEndpoints
{
    public static void MapMatching(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1").WithTags("Matching").RequireAuthorization();
        foreach (int status in new[] { 400, 401, 403, 404, 409, 412, 422, 428, 429, 503 })
            group.WithMetadata(new ProducesResponseTypeAttribute(typeof(ProblemDetails), status, "application/problem+json"));
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(ctx); }
            catch (ContractFailure e) { return HttpProblems.FromError(ctx.HttpContext, e.ToError()); }
        });
        group.MapPost("/trips/{id:guid}/matching-jobs", (Guid id, HttpContext http, MatchingJobs jobs, ICurrentActor actor,
            [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct) =>
                Run("start", id, http, jobs, actor, key ?? "", "", ct)).WithName("MatchingStart").Produces<JobView>(202);
        foreach (var action in new[] { "continue", "cancel" })
        {
            group.MapPost("/matching-jobs/{id:guid}/" + action, (Guid id, HttpContext http, MatchingJobs jobs,
                ICurrentActor actor, [FromHeader(Name = "Idempotency-Key")] string? key,
                [FromHeader(Name = "If-Match")] string? version, CancellationToken ct) =>
                Run(action, id, http, jobs, actor, key ?? "", version ?? "", ct)).WithName("Matching" + action)
                .Produces<JobView>(action == "cancel" ? 200 : 202);
        }
        group.MapGet("/matching-jobs/{id:guid}", async (Guid id, HttpContext http, MatchingJobs jobs, ICurrentActor actor, CancellationToken ct) =>
        {
            var job = await jobs.JobAsync(id, Driver(actor), ct);
            http.Response.Headers.ETag = VersionETag.Format(job.Version);
            return job;
        }).WithName("MatchingStatus");
        group.MapGet("/matching-jobs/{id:guid}/recommendations", async (Guid id, MatchingJobs jobs,
            ICurrentActor actor, CancellationToken ct, int limit = 20, string? cursor = null) =>
        {
            Guid? after = null;
            if (cursor != null)
            {
                if (cursor.Length != 22) throw new ContractFailure(ErrorCodes.BadRequest);
                try { after = new Guid(WebEncoders.Base64UrlDecode(cursor)); }
                catch (FormatException) { throw new ContractFailure(ErrorCodes.BadRequest); }
            }
            var page = await jobs.PageAsync(id, Driver(actor), after, limit, ct);
            return new RecommendationsPage(page.Take(limit).ToArray(),
                page.Count > limit ? WebEncoders.Base64UrlEncode(page[limit - 1].Id.ToByteArray()) : null);
        }).WithName("MatchingList");
        group.MapGet("/matching-jobs/{id:guid}/recommendations/{recommendationId:guid}", async (Guid id, Guid recommendationId,
            MatchingJobs jobs, ICurrentActor actor, CancellationToken ct) =>
        {
            var driver = Driver(actor);
            await jobs.JobAsync(id, driver, ct);
            var r = await jobs.GetCurrentAsync(recommendationId, driver, ct);
            return r?.JobId == id ? RecommendationView.From(r) : throw new ContractFailure(ErrorCodes.NotFound);
        }).WithName("MatchingDetail");
    }

    private static Guid Driver(ICurrentActor actor) => actor.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);

    private static async Task<IResult> Run(string action, Guid id, HttpContext http, MatchingJobs jobs, ICurrentActor actor,
        string key, string header, CancellationToken ct)
    {
        var job = await jobs.CommandAsync(Driver(actor), id, action, key, header, v => VersionETag.CheckIfMatch(header, v), ct);
        http.Response.Headers.ETag = VersionETag.Format(job.Version);
        return action == "cancel" ? TypedResults.Ok(job) : TypedResults.Accepted($"/api/v1/matching-jobs/{job.Id}", job);
    }
}
