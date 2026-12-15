using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using StackExchange.Redis;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Identity.Contracts.V1;

namespace WayCargo.Platform.Tests;

public sealed class MatchingScaleFactAttribute : FactAttribute
{
    public MatchingScaleFactAttribute() => Skip = Environment.GetEnvironmentVariable("WAYCARGO_R07_SCALE") == "1"
        ? new ApiCompositionFactAttribute().Skip : "Set WAYCARGO_R07_SCALE=1 on a fresh isolated integration database.";
}

public sealed partial class ApiCompositionTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [MatchingScaleFact]
    public async Task CompareMatchingRadiiWithColdAndWarmReplay()
    {
        const int seed = 707;
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        string replayScope = "r07-scale-" + Guid.NewGuid().ToString("N");
        int calls = 0;
        void OnCall() => Interlocked.Increment(ref calls);
        await using var app = await StartAsync(mail, certificate, onGeoapifyCall: OnCall, replayScope: replayScope);
        await using var worker = BuildWorker(OnCall, replayScope);
        using var client = CreateClient(app, certificate);
        var database = app.Services.GetRequiredService<NpgsqlDataSource>();
        var redis = app.Services.GetRequiredService<IConnectionMultiplexer>();
        var cache = redis.GetDatabase();
        string prefix = $"waycargo:routing:geoapify:{replayScope}:";
        long ReplayCredits() => (long)cache.HashGet(prefix + "budget", "credits");
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        await using var scope = app.Services.CreateAsyncScope();
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        var (cargo, trip) = SyntheticInput(Guid.Empty);
        var tripId = await PrepareCompetingTripAsync(client, driver, admin, trip);
        var random = new Random(seed);
        var cargoIds = new List<Guid>();
        foreach (var (distance, index) in new[] { 10, 15, 50, 80, 200, 400 }.Select((distance, index) => (distance, index)))
        {
            double offset = (distance + random.NextDouble()) / 111d;
            var pickup = cargo.Pickup.Place.Location;
            var delivery = cargo.Delivery.Place.Location;
            cargoIds.Add(await PublishCargoAsync(client, shipper, cargo with
            {
                Pickup = cargo.Pickup with { Place = cargo.Pickup.Place with { Location = new(pickup.Latitude + offset, pickup.Longitude) } },
                Delivery = cargo.Delivery with { Place = cargo.Delivery.Place with { Location = new(delivery.Latitude + offset, delivery.Longitude) } }
            }, "-" + index.ToString(CultureInfo.InvariantCulture)));
        }
        await worker.StartAsync();
        foreach (var id in cargoIds)
            await EventuallyAsync(ct => ScalarAsync<bool>(database, "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", id, ct));

        var stageDurations = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, active) =>
        {
            if (instrument.Meter.Name == "WayCargo.Matching" && instrument.Name == "stage_duration")
                active.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            string stage = (string)tags[0].Value!;
            lock (stageDurations)
            {
                if (!stageDurations.TryGetValue(stage, out var times)) stageDurations.Add(stage, times = []);
                times.Add(seconds * 1000d);
            }
        });
        listener.Start();
        string tripPath = Root + $"/trips/{tripId}";
        var server = redis.GetServer(redis.GetEndPoints()[0]);
        foreach (var (radius, expected) in new[] { (25, 2), (100, 4), (500, 6) })
        {
            using var current = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
            using var updated = await SendAsync(client, HttpMethod.Patch, tripPath + "/search-radius", driver.AccessToken,
                JsonContent.Create(new { searchRadiusKm = radius }, options: WireJson.Options),
                key: $"radius-{radius}", version: current.Headers.ETag!.Tag);
            await ReadAsync(updated, HttpStatusCode.OK);
            await foreach (var key in server.KeysAsync(pattern: prefix + "cache:*"))
                await cache.KeyDeleteAsync(key);
            foreach (string phase in new[] { "cold", "warm" })
            {
                lock (stageDurations) stageDurations.Clear();
                long creditsBefore = ReplayCredits();
                int callsBefore = Volatile.Read(ref calls);
                var elapsed = Stopwatch.StartNew();
                using var start = await SendAsync(client, HttpMethod.Post, tripPath + "/matching-jobs",
                    driver.AccessToken, key: $"scale-{radius}-{phase}");
                Guid job = (await ReadAsync(start, HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
                double startMs = elapsed.Elapsed.TotalMilliseconds;
                string path = Root + $"/matching-jobs/{job}";
                string? state = null, reason = null;
                await EventuallyAsync(async _ =>
                {
                    using var response = await SendAsync(client, HttpMethod.Get, path, driver.AccessToken);
                    var status = await ReadAsync(response, HttpStatusCode.OK);
                    state = status.GetProperty("state").GetString();
                    reason = status.GetProperty("reason").GetString();
                    if (state is "Queued" or "Running") return false;
                    Assert.Equal(expected, status.GetProperty("processed").GetInt32());
                    return true;
                });
                double jobMs = elapsed.Elapsed.TotalMilliseconds;
                var polls = new double[30];
                for (int i = 0; i < polls.Length; i++)
                {
                    long before = Stopwatch.GetTimestamp();
                    using var page = await SendAsync(client, HttpMethod.Get, path + "/recommendations?limit=1", driver.AccessToken);
                    var results = await ReadAsync(page, HttpStatusCode.OK);
                    Assert.Equal(expected, results.GetProperty("totalCount").GetInt32());
                    Assert.Single(results.GetProperty("items").EnumerateArray());
                    polls[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                }
                Array.Sort(polls);
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"seed={seed} radius={radius} phase={phase} candidates={expected} state={state} reason={reason} " +
                    $"enqueue_ms={startMs:F2} job_ms={jobMs:F2} poll_p50_ms={polls[14]:F2} poll_p95_ms={polls[28]:F2} " +
                    $"poll_p99_ms={polls[29]:F2} replay_calls={calls - callsBefore} local_credits={ReplayCredits() - creditsBefore}"));
                lock (stageDurations)
                    foreach (var (stage, times) in stageDurations)
                        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"stage={stage} count={times.Count} total_ms={times.Sum():F2}"));
            }
        }
    }
}
