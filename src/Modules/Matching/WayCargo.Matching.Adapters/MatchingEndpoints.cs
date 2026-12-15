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

public sealed record StopEstimate(StopKind Kind, DateTimeOffset Arrival, DateTimeOffset Departure, Window Window, string Zone,
    Guid? StopId = null, StopTiming? Timing = null, StopState? State = null, DateTimeOffset? ActualAt = null);
public sealed record NewCargoStop(StopKind Kind, Point Location);
public sealed record RecommendationView(Guid Id, Guid CargoId, DateTimeOffset ValidUntil, Money Revenue,
    Economics Economics, long AdditionalMeters, long DrivingSeconds, long TotalSeconds, decimal MinimumKg,
    decimal MinimumM3, ImmutableArray<string> Warnings, GeoJsonMultiLineString? Route, ImmutableArray<StopEstimate> Stops,
    long CargoVersion, long TripVersion, GeoJsonMultiLineString? BaselineRoute,
    ImmutableArray<Point> BaselineStops, ImmutableArray<NewCargoStop> CargoStops,
    RecommendationSource Source, FinishChange? FinishChange = null, bool? SearchIncomplete = null,
    TripTimeComparison? Time = null)
{
    internal static RecommendationView From(RecommendationSnapshot r, TripSnapshot trip, ActiveRouteComparison? comparison)
    {
        if (trip.State == TripState.Planned)
            comparison = new(trip.CurrentRoute.Route.Lines, r.ProposedRoute.Route.Lines,
                [.. trip.CurrentRoute.Stops.Select(s => s.Stop.Visit.Place.Location)]);
        return new(r.Id, r.Terms.CargoId, r.ValidUntil, r.Terms.Price, r.Economics, r.AdditionalMeters,
            r.AdditionalDrivingSeconds, r.AdditionalTotalSeconds, r.ProposedRoute.Capacity.Min(c => c.RemainingKg),
            r.ProposedRoute.Capacity.Min(c => c.RemainingM3), r.Warnings,
            comparison is null ? null : GeoJsonMultiLineString.FromLines(comparison.Proposal),
            [.. r.ProposedRoute.Stops.Select(s => new StopEstimate(s.Stop.Kind, s.Arrival, s.Departure,
                s.Stop.Visit.Window, s.Stop.Visit.Place.TimeZoneId, s.Stop.Id, s.Timing, s.Stop.State, s.Stop.ActualAt))],
            r.Inputs.CargoVersion, r.Inputs.TripVersion,
            comparison is null ? null : GeoJsonMultiLineString.FromLines(comparison.Baseline), comparison?.Stops ?? [],
            comparison is null ? [] : [.. r.ProposedRoute.Stops.Where(s => s.Stop.CargoId == r.Terms.CargoId)
                .Select(s => new NewCargoStop(s.Stop.Kind, s.Stop.Visit.Place.Location))], r.Source,
            r.FinishChange, r.SearchIncomplete ? true : null, r.Time);
    }
}

public sealed record RecommendationsPage(RecommendationSummary[] Items, string? NextCursor, int TotalCount);
public sealed record ManualRecommendation(Guid Id);
public sealed record PrimaryCargoReceipt(Guid Id, DateTimeOffset ValidUntil);

public static class MatchingEndpoints
{
    public const string JobPolicy = "matching-jobs";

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
                Run("start", id, http, jobs, actor, key ?? "", "", ct)).WithName("MatchingStart")
                .RequireRateLimiting(JobPolicy).Produces<JobView>(202);
        group.MapPost("/trips/{id:guid}/manual-recommendations/{cargoId:guid}", async (Guid id, Guid cargoId,
            ManualMatching manual, ICurrentActor actor, [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct) =>
                new ManualRecommendation(await manual.CalculateAsync(Driver(actor), id, cargoId, key ?? "", ct)))
            .WithName("MatchingManualCalculate");
        group.MapGet("/manual-recommendations/{id:guid}", async (Guid id, ManualMatching manual,
            HttpContext http, ICurrentActor actor, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var detail = await manual.GetCurrentAsync(Driver(actor), id, ct);
            return RecommendationView.From(detail.Snapshot, detail.Trip, detail.ActiveRoutes);
        }).WithName("MatchingManualDetail");
        group.MapPost("/primary-cargo-calculations", async (PrimaryCargoRequest request, PrimaryCargoMatching matching,
            ICurrentActor actor, [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct) =>
        {
            var result = await matching.CalculateAsync(Driver(actor), request, key ?? "", ct);
            return new PrimaryCargoReceipt(result.Id, result.ValidUntil);
        }).WithName("MatchingPrimaryCargoCalculate");
        group.MapGet("/primary-cargo-calculations/{id:guid}", (Guid id, IPrimaryCargoCalculationReader reader,
            ICurrentActor actor, CancellationToken ct) => reader.GetCurrentAsync(Driver(actor), id, ct))
            .WithName("MatchingPrimaryCargoDetail");
        foreach (var action in new[] { "continue", "cancel" })
        {
            var endpoint = group.MapPost("/matching-jobs/{id:guid}/" + action, (Guid id, HttpContext http, MatchingJobs jobs,
                ICurrentActor actor, [FromHeader(Name = "Idempotency-Key")] string? key,
                [FromHeader(Name = "If-Match")] string? version, CancellationToken ct) =>
                Run(action, id, http, jobs, actor, key ?? "", version ?? "", ct)).WithName("Matching" + action)
                .Produces<JobView>(action == "cancel" ? 200 : 202);
            if (action == "continue") endpoint.RequireRateLimiting(JobPolicy);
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
            var (page, total) = await jobs.PageAsync(id, Driver(actor), after, limit, ct);
            return new RecommendationsPage(page.Take(limit).ToArray(),
                page.Count > limit ? WebEncoders.Base64UrlEncode(page[limit - 1].Id.ToByteArray()) : null, total);
        }).WithName("MatchingList");
        group.MapGet("/matching-jobs/{id:guid}/recommendations/{recommendationId:guid}", async (Guid id, Guid recommendationId,
            HttpContext http, MatchingJobs jobs, ICurrentActor actor, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var detail = await jobs.GetCurrentAsync(id, recommendationId, Driver(actor), ct);
            return detail is { } result ? RecommendationView.From(result.Snapshot, result.Trip, result.ActiveRoutes)
                : throw new ContractFailure(ErrorCodes.NotFound);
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
