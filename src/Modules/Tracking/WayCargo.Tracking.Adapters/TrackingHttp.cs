using System.Buffers.Binary;
using System.Text.Json;
using System.Threading.RateLimiting;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Tracking.Application;

namespace WayCargo.Tracking.Presentation;

public static class TrackingHttp
{
    public sealed record HistoryPage(IReadOnlyList<GpsPosition> Items, string? NextCursor);

    private const int MaxBodyBytes = 32 * 1024;
    private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

    public static IServiceCollection AddTrackingEndpoints(this IServiceCollection services)
    {
        services.AddScoped<TrackingAccess>();
        services.AddScoped<TrackingService>();
        services.TryAddSingleton<TrackingSubscriptions>();
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<TrackingOptions>();
            return PartitionedRateLimiter.Create<Guid, Guid>(actorId => RateLimitPartition.GetSlidingWindowLimiter(
                actorId, _ => new SlidingWindowRateLimiterOptions
                {
                    Window = RateWindow, SegmentsPerWindow = 6, PermitLimit = options.BatchesPerMinute
                }));
        });
        services.AddSignalR().AddJsonProtocol(options => WireJson.Configure(options.PayloadSerializerOptions));
        return services;
    }

    public static void MapTracking(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1").WithTags("Tracking").RequireAuthorization();
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(invocation);
            }
            catch (ContractFailure failure)
            {
                return HttpProblems.FromError(http, failure.ToError());
            }
            catch (NpgsqlException) when (!http.RequestAborted.IsCancellationRequested)
            {
                return HttpProblems.FromError(http, new(ErrorCodes.ProviderUnavailable));
            }
        });
        group.MapPost("/trips/{tripId:guid}/gps/batches", RecordAsync).WithName("TrackingRecordSamples")
            .WithDescription("Accepts 1–100 samples. Reuse each sample ID when retrying delivery.")
            .Accepts<GpsBatch>("application/json").Produces<GpsReceipt>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(413).ProducesProblem(415).ProducesProblem(422)
            .ProducesProblem(429).ProducesProblem(503);
        group.MapGet("/orders/{orderId:guid}/tracking/latest", LatestAsync).WithName("TrackingLatest")
            .Produces<LatestPosition>().ProducesProblem(401).ProducesProblem(404).ProducesProblem(503);
        group.MapGet("/orders/{orderId:guid}/tracking/history", HistoryAsync).WithName("TrackingHistory")
            .Produces<HistoryPage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(404)
            .ProducesProblem(422).ProducesProblem(503);
        endpoints.MapHub<TrackingHub>("/hubs/tracking", options => options.CloseOnAuthenticationExpiration = true)
            .RequireAuthorization()
            .ExcludeFromDescription();
    }

    private static async Task<IResult> RecordAsync(Guid tripId, HttpContext http, ICurrentActor actor,
        PartitionedRateLimiter<Guid> limiter, TrackingService service, PostgresUnitOfWork transaction, CancellationToken ct)
    {
        var actorId = ActorId(actor);
        using var lease = limiter.AttemptAcquire(actorId);
        if (!lease.IsAcquired)
        {
            var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? retry : RateWindow;
            return HttpProblems.FromError(http, new(ErrorCodes.QuotaExceeded), retryAfter);
        }

        var request = http.Request;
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
        if (count > MaxBodyBytes)
        {
            throw new ContractFailure(ErrorCodes.PayloadTooLarge);
        }

        GpsBatch batch;
        try
        {
            batch = JsonSerializer.Deserialize<GpsBatch>(bytes.AsSpan(0, count), WireJson.Options) ??
                throw new ContractFailure(ErrorCodes.BadRequest);
        }
        catch (JsonException)
        {
            throw new ContractFailure(ErrorCodes.BadRequest);
        }

        return TypedResults.Ok(await transaction.ExecuteAsync(token => service.RecordAsync(tripId, actorId, batch, token), ct));
    }

    private static async Task<IResult> LatestAsync(Guid orderId, ICurrentActor actor, TrackingAccess access,
        TrackingService service, CancellationToken ct)
    {
        var grant = await RequireGrantAsync(orderId, ActorId(actor), access, ct);
        var result = await service.LatestAsync(grant, ct);
        var confirmed = await RequireGrantAsync(orderId, grant.ViewerId, access, ct);
        if (result.Position is { } position && !confirmed.Allows(grant.TripId, position))
        {
            throw new ContractFailure(ErrorCodes.NotFound);
        }
        return TypedResults.Ok(result);
    }

    private static async Task<IResult> HistoryAsync(Guid orderId, ICurrentActor actor, TrackingAccess access,
        TrackingService service, CancellationToken ct, int limit = 50, string? cursor = null)
    {
        var grant = await RequireGrantAsync(orderId, ActorId(actor), access, ct);
        var result = await service.HistoryAsync(grant, DecodeCursor(cursor), limit, ct);
        var confirmed = await RequireGrantAsync(orderId, grant.ViewerId, access, ct);
        if (result.Items.Any(position => !confirmed.Allows(grant.TripId, position)))
        {
            throw new ContractFailure(ErrorCodes.NotFound);
        }
        return TypedResults.Ok(new HistoryPage(result.Items, result.Next is { } next ? EncodeCursor(next) : null));
    }

    private static string EncodeCursor(HistoryCursor cursor)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(bytes, cursor.RecordedAt.UtcTicks);
        BinaryPrimitives.WriteInt64BigEndian(bytes[8..], cursor.Id);
        return WebEncoders.Base64UrlEncode(bytes);
    }

    private static HistoryCursor? DecodeCursor(string? cursor)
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
                var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes);
                var id = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(8));
                if (ticks >= 0 && ticks <= DateTimeOffset.MaxValue.UtcTicks && id > 0 &&
                    WebEncoders.Base64UrlEncode(bytes) == cursor)
                {
                    return new(new DateTimeOffset(ticks, TimeSpan.Zero), id);
                }
            }
        }
        catch (FormatException)
        {
            // A malformed cursor is a request error.
        }
        throw new ContractFailure(ErrorCodes.BadRequest);
    }

    private static async Task<TrackingGrant> RequireGrantAsync(Guid orderId, Guid viewerId, TrackingAccess access,
        CancellationToken ct) =>
        await access.GetGrantAsync(orderId, viewerId, ct) ?? throw new ContractFailure(ErrorCodes.NotFound);

    private static Guid ActorId(ICurrentActor actor) =>
        actor.UserId is { } id && id != Guid.Empty ? id : throw new ContractFailure(ErrorCodes.Unauthorized);

}
