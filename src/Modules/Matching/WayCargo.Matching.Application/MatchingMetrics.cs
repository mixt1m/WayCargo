using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace WayCargo.Matching.Application;

public static class MatchingMetrics
{
    private static readonly Meter Meter = new("WayCargo.Matching");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("stage_duration", "s");
    private static readonly Histogram<int> Candidates = Meter.CreateHistogram<int>("candidate_batch");
    private static readonly Counter<long> Checkpoints = Meter.CreateCounter<long>("checkpoints");
    private static readonly Counter<long> Passes = Meter.CreateCounter<long>("passes");

    public static void RecordStage(string stage, long start) => RecordStage(stage, Stopwatch.GetElapsedTime(start));

    public static void RecordStage(string stage, TimeSpan duration) =>
        Duration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("stage", stage));

    public static void RecordCandidates(int count) => Candidates.Record(count);

    public static void RecordCheckpoint() => Checkpoints.Add(1);

    public static void RecordPass(string state, string? reason) =>
        Passes.Add(1, new("state", state), new("reason", reason ?? "none"));
}
