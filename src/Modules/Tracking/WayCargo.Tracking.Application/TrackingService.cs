using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.Tracking.Application;

public sealed class TrackingService(IGpsStore store, TrackingAccess access, TimeProvider clock, TrackingOptions options)
{
    public async Task<GpsReceipt> RecordAsync(Guid tripId, Guid actorId, GpsBatch batch, CancellationToken ct)
    {
        await access.RequireDriverAsync(tripId, actorId, ct);
        var now = clock.GetUtcNow();
        var samples = GpsValidation.Validate(batch, now, options);
        var inserted = await store.AppendAsync(tripId, samples, now, ct);
        return new(inserted, samples.Length - inserted);
    }

    public async Task<LatestPosition> LatestAsync(TrackingGrant grant, CancellationToken ct)
    {
        var position = await store.LatestAsync(grant.TripId, VisibleWindow(grant), ct);
        var stale = position is not null &&
            clock.GetUtcNow() - position.RecordedAt > TimeSpan.FromSeconds(options.StaleAfterSeconds);
        return new(position, stale, options.StaleAfterSeconds);
    }

    public async Task<PositionHistory> HistoryAsync(TrackingGrant grant, HistoryCursor? before, int limit,
        CancellationToken ct)
    {
        if (limit is < 1 or > TrackingOptions.MaxHistoryPage ||
            (before is { } cursor && (cursor.Id <= 0 || cursor.RecordedAt.Offset != TimeSpan.Zero)))
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }
        var rows = await store.HistoryAsync(grant.TripId, VisibleWindow(grant), before, limit + 1, ct);
        return rows.Count > limit
            ? new(rows.Take(limit).ToArray(), new(rows[limit - 1].RecordedAt, rows[limit - 1].Id))
            : new(rows, null);
    }

    private Window VisibleWindow(TrackingGrant grant)
    {
        var now = clock.GetUtcNow();
        var cutoff = now.AddDays(-options.RetentionDays);
        return new(grant.Window.Start > cutoff ? grant.Window.Start : cutoff,
            grant.Window.End < now ? grant.Window.End : now);
    }
}
