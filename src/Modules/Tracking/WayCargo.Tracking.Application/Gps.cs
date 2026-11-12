using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.Tracking.Application;

public sealed record GpsSample([property: JsonRequired] Guid ClientSampleId,
    [property: JsonRequired] DateTimeOffset RecordedAt, [property: JsonRequired] double Latitude,
    [property: JsonRequired] double Longitude, [property: JsonRequired] double AccuracyMeters,
    double? SpeedMetersPerSecond = null, double? HeadingDegrees = null);

public sealed record GpsBatch(IReadOnlyList<GpsSample?>? Samples);
public sealed record GpsReceipt(int Inserted, int Duplicates);
public sealed record GpsPosition(long Id, Guid ClientSampleId, DateTimeOffset RecordedAt,
    DateTimeOffset ReceivedAt, Point Location, double AccuracyMeters, double? SpeedMetersPerSecond,
    double? HeadingDegrees);

public sealed record LatestPosition(GpsPosition? Position, bool IsStale, int StaleAfterSeconds);
public sealed record HistoryCursor(DateTimeOffset RecordedAt, long Id);
public sealed record PositionHistory(IReadOnlyList<GpsPosition> Items, HistoryCursor? Next);

public sealed class TrackingOptions
{
    public const int MaxBatchSize = 100;
    public const int MaxHistoryPage = 100;
    public int StaleAfterSeconds { get; set; } = 60;
    public int RetentionDays { get; set; } = 30;
    public int FutureToleranceSeconds { get; set; } = 30;
    public int CleanupIntervalSeconds { get; set; } = 3600;
    public int CleanupBatchSize { get; set; } = 5000;
    public int SubscriptionPollSeconds { get; set; } = 2;
    public int BatchesPerMinute { get; set; } = 30;

    public bool IsValid() =>
        RetentionDays is >= 1 and <= 365 && StaleAfterSeconds >= 1 &&
        StaleAfterSeconds < RetentionDays * 86400 && FutureToleranceSeconds is >= 0 and <= 300 &&
        CleanupIntervalSeconds is >= 1 and <= 86400 && CleanupBatchSize is >= 1 and <= 10000 &&
        SubscriptionPollSeconds is >= 1 and <= 10 && BatchesPerMinute is >= 6 and <= 600;
}

public static class GpsValidation
{
    public static GpsSample[] Validate(GpsBatch batch, DateTimeOffset now, TrackingOptions options)
    {
        if (batch.Samples is not { Count: >= 1 and <= TrackingOptions.MaxBatchSize } samples)
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        var oldest = now.AddDays(-options.RetentionDays);
        var newest = now.AddSeconds(options.FutureToleranceSeconds);
        var valid = new List<GpsSample>(samples.Count);
        foreach (var sample in samples)
        {
            if (sample is null || sample.ClientSampleId == Guid.Empty || sample.RecordedAt.Offset != TimeSpan.Zero ||
                sample.RecordedAt < oldest || sample.RecordedAt > newest ||
                !InRange(sample.Latitude, -90, 90) || !InRange(sample.Longitude, -180, 180) ||
                !InRange(sample.AccuracyMeters, 0, double.MaxValue) ||
                (sample.SpeedMetersPerSecond is { } speed && !InRange(speed, 0, double.MaxValue)) ||
                (sample.HeadingDegrees is { } heading && (!InRange(heading, 0, 360) || heading == 360)))
            {
                throw new ContractFailure(ErrorCodes.InvalidInput);
            }

            valid.Add(sample);
        }

        return [.. valid];
    }

    private static bool InRange(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;
}

public interface IGpsStore
{
    Task<int> AppendAsync(Guid tripId, IReadOnlyList<GpsSample> samples, DateTimeOffset receivedAt, CancellationToken ct);
    Task<GpsPosition?> LatestAsync(Guid tripId, Window window, CancellationToken ct);
    Task<IReadOnlyList<GpsPosition>> HistoryAsync(Guid tripId, Window window, HistoryCursor? before,
        int limit, CancellationToken ct);
    Task<int> DeleteExpiredAsync(DateTimeOffset cutoff, int limit, CancellationToken ct);
}
