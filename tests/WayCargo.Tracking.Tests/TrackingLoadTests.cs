using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Tracking.Application;

namespace WayCargo.Tracking.Tests;

public sealed class TrackingLoadFactAttribute : FactAttribute
{
    public TrackingLoadFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("WAYCARGO_TRACKING_TEST_POSTGRES") is null ||
            Environment.GetEnvironmentVariable("WAYCARGO_TRACKING_LOAD") != "1")
        {
            Skip = "Set WAYCARGO_TRACKING_TEST_POSTGRES to a dedicated database and WAYCARGO_TRACKING_LOAD=1.";
        }
    }
}

public sealed class TrackingLoadTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [TrackingLoadFact]
    public async Task MeasureGpsBatchLatency()
    {
        await using var seed = await TrackingHost.StartAsync();
        await using (var sql = seed.Database.CreateCommand("""
            INSERT INTO tracking.samples
                (trip_id, client_sample_id, recorded_at, received_at, location, accuracy_meters)
            SELECT md5('tracking-load-trip-' || trip)::uuid,
                md5('tracking-load-sample-' || trip || '/' || sample)::uuid,
                @reference - make_interval(secs => sample * 10),
                @reference - make_interval(secs => sample * 10),
                ST_SetSRID(ST_MakePoint(37 + (trip % 100) * 0.001, 55 + sample * 0.001),4326)::geography, 10
            FROM generate_series(1,5000) AS trip CROSS JOIN generate_series(1,200) AS sample
            ON CONFLICT (trip_id,client_sample_id) DO NOTHING;
            ANALYZE tracking.samples;
            """))
        {
            sql.CommandTimeout = 180;
            sql.Parameters.AddWithValue("reference", seed.Clock.Now);
            await sql.ExecuteNonQueryAsync();
        }

        foreach (var rate in new[] { 10, 50, 100 })
        {
            await using var host = await TrackingHost.StartAsync(new() { BatchesPerMinute = 600 });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var endpoint = $"/api/v1/trips/{host.Ports.TripId}/gps/batches";
            const int durationSeconds = 5;
            const int samplesPerBatch = 100;
            var payloads = Enumerable.Range(0, rate * durationSeconds + 20)
                .Select(batch => WireJson.SerializeCanonical(new GpsBatch(
                    [.. Enumerable.Range(0, samplesPerBatch).Select(sample => CreateSample(batch, sample))])))
                .ToArray();

            for (var index = 0; index < 20; index++)
            {
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(index)).Status);
            }

            var elapsed = Stopwatch.StartNew();
            var requests = new List<Task<(HttpStatusCode Status, double Ms)>>();
            for (var index = 0; index < rate * durationSeconds; index++)
            {
                var delay = TimeSpan.FromSeconds((double)index / rate) - elapsed.Elapsed;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct);
                }
                requests.Add(SendAsync(index + 20));
            }

            var results = await Task.WhenAll(requests);
            var ordered = results.Select(result => result.Ms).Order().ToArray();
            var errors = results.Count(result => result.Status != HttpStatusCode.OK);
            output.WriteLine(FormattableString.Invariant(
                $"target={rate} RPS, achieved={results.Length / elapsed.Elapsed.TotalSeconds:F1} RPS, requests={results.Length}, errors={errors}, batch={samplesPerBatch}, p50={Percentile(.50):F2} ms, p95={Percentile(.95):F2} ms, p99={Percentile(.99):F2} ms"));
            Assert.Equal(0, errors);

            double Percentile(double p) => ordered[(int)Math.Ceiling(p * ordered.Length) - 1];

            GpsSample CreateSample(int batch, int sample)
            {
                Span<byte> id = stackalloc byte[16];
                id.Clear();
                BinaryPrimitives.WriteInt32LittleEndian(id, batch);
                BinaryPrimitives.WriteInt32LittleEndian(id[4..], sample);
                id[15] = 1;
                return new(new Guid(id), host.Clock.Now.AddSeconds(-1).AddMilliseconds(sample * -1), 55, 37, 10);
            }

            async Task<(HttpStatusCode Status, double Ms)> SendAsync(int index)
            {
                using var content = new ByteArrayContent(payloads[index]);
                content.Headers.ContentType = new("application/json");
                var started = Stopwatch.GetTimestamp();
                using var response = await host.SendAsync(HttpMethod.Post, endpoint, host.Ports.Driver, content, ct);
                var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (response.IsSuccessStatusCode)
                {
                    var receipt = await response.Content.ReadFromJsonAsync<GpsReceipt>(WireJson.Options, ct);
                    Assert.Equal(samplesPerBatch, receipt?.Inserted);
                }
                return (response.StatusCode, elapsedMs);
            }
        }
    }
}
