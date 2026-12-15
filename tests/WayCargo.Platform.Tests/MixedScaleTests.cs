using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Presentation;
using WayCargo.Tracking.Application;

namespace WayCargo.Platform.Tests;

public sealed class MixedScaleFactAttribute : FactAttribute
{
    public MixedScaleFactAttribute() => Skip = Environment.GetEnvironmentVariable("WAYCARGO_R08_SCALE") == "1"
        ? new ApiCompositionFactAttribute().Skip : "Requires a fresh R08 scale database.";
}

public sealed partial class ApiCompositionTests
{
    // CI discovers this test too. Only an explicit local run may populate the dedicated database.
    [MixedScaleFact]
    public async Task MixedScale()
    {
        const string database = "waycargo_scale_r08";
        Assert.Equal(database, new NpgsqlConnectionStringBuilder(Setting("Postgres")).Database);
        Assert.EndsWith("/" + database, Setting("RabbitMq"), StringComparison.Ordinal);
        string directory = Environment.GetEnvironmentVariable("WAYCARGO_R08_RESULTS")!;
        string prefix = "r08-" + Guid.NewGuid().ToString("N");
        void Configure(IConfiguration config) => config["Mongo:Database"] = database;
        using var certificate = CreateCertificate();
        var mail = new Mailbox();
        using var ai = new DescriptionReplay();
        await using var api = await StartAsync(mail, certificate, replayScope: prefix, configure: Configure, descriptionReplay: ai);
        int faults = 0;
        async Task<HttpResponseMessage?> GeoAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(60, ct);
            if (request.RequestUri!.AbsolutePath == "/v1/routematrix" && Interlocked.Decrement(ref faults) >= 0)
                return new(HttpStatusCode.ServiceUnavailable);
            return null;
        }
        await using var worker = BuildWorker(replayScope: prefix, replayOverride: GeoAsync, configure: Configure);
        using var client = CreateClient(api, certificate);
        var db = api.Services.GetRequiredService<NpgsqlDataSource>();
        await using var scope = api.Services.CreateAsyncScope();
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var (cargo, trip) = SyntheticInput(Guid.Empty);
        var tripId = await PrepareCompetingTripAsync(client, driver, admin, trip);
        var gps = new List<(Guid Id, SessionResponse Session)>();
        for (int i = 0; i < 3; i++)
        {
            var owner = await RegisterAsync(client, mail, BusinessRole.Driver);
            var active = await PrepareCompetingTripAsync(client, owner, admin, trip);
            using var response = await SendAsync(client, HttpMethod.Post, Root + $"/trips/{active}/activate",
                owner.AccessToken, key: "activate", version: "\"2\"");
            await ReadAsync(response, HttpStatusCode.OK);
            gps.Add((active, owner));
        }
        var cargoId = await PublishCargoAsync(client, shipper, cargo);
        await using (var seed = db.CreateCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Scale.sql"))))
        {
            seed.CommandTimeout = 240;
            seed.Parameters.AddWithValue("driver", driver.Profile.Id);
            seed.Parameters.AddWithValue("trip", tripId);
            seed.Parameters.AddWithValue("cargo", cargoId);
            await seed.ExecuteNonQueryAsync();
        }
        await worker.StartAsync();
        await EventuallyAsync(ct => ScalarAsync<bool>(db,
            "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", cargoId, ct));
        await using (var verify = db.CreateCommand("""
            SELECT (SELECT count(*) FROM cargo.listings)=100000 AND
              (SELECT count(*) FROM cargo.listings WHERE state='Published')=20000 AND
              (SELECT count(*) FROM matching.cargo_candidates WHERE published)=20000 AND
              (SELECT count(*) FROM trips.trips)=5000 AND (SELECT count(*) FROM tracking.samples)=1000000 AND
              (SELECT count(*) FROM identity.user_roles u JOIN identity.roles r ON r.id=u.role_id WHERE r.name='Driver')=10000
            """))
            Assert.Equal(true, await verify.ExecuteScalarAsync());

        string path = Root + "/trips/" + tripId;
        using (var warm = await SendAsync(client, HttpMethod.Post, path + "/matching-jobs", driver.AccessToken, key: "warm"))
        {
            var id = (await ReadAsync(warm, HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
            await EventuallyAsync(ct => ScalarAsync<bool>(db,
                "SELECT state NOT IN ('Queued','Running') FROM matching.jobs WHERE id=$1", id, ct));
        }
        int sequence = 0, batch = 0, phase = 0;
        var far = cargo with { Pickup = cargo.Pickup with { Place = cargo.Pickup.Place with { Location = new(54, 41) } } };
        var redis = api.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
        var cache = redis.GetDatabase();
        var server = redis.GetServer(redis.GetEndPoints()[0]);
        foreach (int rate in new[] { 10, 50, 100 })
        foreach (int radius in new[] { 25, 100, 500 })
        {
            string label = $"{rate}-{radius}";
            using var current = await SendAsync(client, HttpMethod.Get, path, driver.AccessToken);
            using var update = await SendAsync(client, HttpMethod.Patch, path + "/search-radius", driver.AccessToken,
                JsonContent.Create(new { searchRadiusKm = radius }), key: label, version: current.Headers.ETag!.Tag);
            await ReadAsync(update, HttpStatusCode.OK);
            await Task.Delay(1000);
            if (phase == 0)
            {
                await foreach (var key in server.KeysAsync(pattern: $"waycargo:routing:geoapify:{prefix}:cache:*"))
                    await cache.KeyDeleteAsync(key);
            }
            long creditsBefore = (long)await cache.HashGetAsync($"waycargo:routing:geoapify:{prefix}:budget", "credits");
            Interlocked.Exchange(ref faults, 3);
            var samples = new ConcurrentDictionary<string, ConcurrentQueue<double>>(StringComparer.Ordinal);
            void Record(string name, double value) => samples.GetOrAdd(name, _ => new()).Enqueue(value);
            using var meter = new MeterListener();
            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name is "WayCargo.Matching" or "WayCargo.Routing" ||
                    instrument.Name == "waycargo.projection.lag") listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<double>((i, value, tags, _) =>
                Record(i.Name == "stage_duration" ? (string)tags[0].Value! : i.Name, value * 1000));
            meter.SetMeasurementEventCallback<long>((i, value, tags, _) =>
                Record(string.Join(".", new[] { i.Name }.Concat(tags.ToArray().Select(t => t.Value?.ToString()))), value));
            meter.SetMeasurementEventCallback<int>((i, value, _, _) => Record(i.Name, value));
            meter.Start();

            var jobs = new ConcurrentQueue<Guid>();
            string? readableJob = null;
            var pending = new ConcurrentDictionary<Guid, long>();
            var drafts = new ConcurrentQueue<Guid>();
            using var slots = new SemaphoreSlim(64);
            int running = 0;
            async Task RequestAsync(int index)
            {
                await slots.WaitAsync();
                Record("parallel", Interlocked.Increment(ref running));
                var stamp = Stopwatch.GetTimestamp();
                string op = "read";
                try
                {
                    var n = Interlocked.Increment(ref sequence);
                    var method = HttpMethod.Get;
                    string url = index % 2 == 0 ? path : Root + "/cargo/" + cargoId;
                    string token = index % 2 == 0 ? driver.AccessToken : shipper.AccessToken;
                    HttpContent? body = null;
                    string? version = null;
                    string? key = null;
                    if (index % (4 * rate) == 0)
                    {
                        op = "enqueue";
                        url = path + "/matching-jobs";
                        method = HttpMethod.Post;
                        token = driver.AccessToken;
                        key = "job-" + n;
                    }
                    else if (index % rate == 1)
                    {
                        op = "gps";
                        var (id, session) = gps[Interlocked.Increment(ref batch) % gps.Count];
                        url = Root + $"/trips/{id}/gps/batches";
                        token = session.AccessToken;
                        method = HttpMethod.Post;
                        var now = DateTimeOffset.UtcNow;
                        body = JsonContent.Create(new GpsBatch([.. Enumerable.Range(0, 10).Select(k =>
                            new GpsSample(Guid.NewGuid(), now.AddMilliseconds(k - 10), 54, 101.15, 5))]), options: WireJson.Options);
                    }
                    else if (index == 2 && phase % 2 == 0)
                    {
                        op = "ai";
                        url = Root + "/ai/cargo-description";
                        token = shipper.AccessToken;
                        method = HttpMethod.Post;
                        body = Json("""{"title":"Мебель","groups":[{"quantity":2,"cuboid":true,"massKg":"10","allowedOrientations":["XYZ"],"stackable":true,"uniformMass":true,"constraintsKnown":false,"size":{"lengthMm":1000,"widthMm":500,"heightMm":500}}]}""");
                    }
                    else if (index % 10 == 3)
                    {
                        method = HttpMethod.Post;
                        token = shipper.AccessToken;
                        key = "write-" + n;
                        if (drafts.TryDequeue(out var draft))
                        {
                            op = "publish";
                            url = Root + $"/cargo/{draft}/publish";
                            version = "\"1\"";
                            body = Json("{}");
                        }
                        else
                        {
                            op = "create";
                            url = Root + "/cargo";
                            body = JsonContent.Create(far, options: WireJson.Options);
                        }
                    }
                    else if (index % 5 == 4 && Volatile.Read(ref readableJob) is { } job)
                    {
                        op = "page";
                        url = Root + $"/matching-jobs/{job}/recommendations?limit=10";
                        token = driver.AccessToken;
                    }
                    using var response = await SendAsync(client, method, url, token, body, key, version);
                    double ms = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
                    Record("http", ms);
                    if (!response.IsSuccessStatusCode)
                    {
                        Record($"error.{op}.{(int)response.StatusCode}", ms);
                        return;
                    }
                    Record("http." + op, ms);
                    if (op is "read" or "create" or "publish") Record("crud", ms);
                    if (op is "create" or "enqueue" or "page" or "gps")
                    {
                        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
                        if (op == "create") drafts.Enqueue(result.GetProperty("id").GetGuid());
                        if (op == "enqueue")
                        {
                            var id = result.GetProperty("id").GetGuid();
                            pending[id] = stamp;
                            jobs.Enqueue(id);
                        }
                        if (op == "page") Record("pageSize", result.GetProperty("items").GetArrayLength());
                        if (op == "gps") Record("inserted", result.GetProperty("inserted").GetInt32());
                    }
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
                {
                    Record("http", Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
                    Record("error." + op + ".transport", 1);
                }
                finally
                {
                    Interlocked.Decrement(ref running);
                    slots.Release();
                }
            }

            var started = DateTimeOffset.UtcNow;
            var clock = Stopwatch.StartNew();
            using var monitor = new CancellationTokenSource();
            async Task MonitorAsync()
            {
                using var process = Process.GetCurrentProcess();
                var last = process.TotalProcessorTime;
                var at = clock.Elapsed;
                bool initial = true;
                while (!monitor.IsCancellationRequested)
                {
                    await using var query = db.CreateCommand("SELECT id,state,processed FROM matching.jobs ORDER BY id");
                    await using var states = await query.ExecuteReaderAsync();
                    int queued = 0;
                    while (await states.ReadAsync())
                    {
                        string state = states.GetString(1);
                        var id = states.GetGuid(0);
                        if (states.GetInt32(2) > 0 && jobs.Contains(id))
                            Volatile.Write(ref readableJob, id.ToString());
                        if (state == "Queued") queued++;
                        if (state is not ("Queued" or "Running") && pending.TryRemove(states.GetGuid(0), out long submitted))
                            Record("endToEnd", Stopwatch.GetElapsedTime(submitted).TotalMilliseconds);
                    }
                    Record("queued", queued);
                    process.Refresh();
                    var cpu = process.TotalProcessorTime;
                    var end = clock.Elapsed;
                    if (!initial) Record("cpu", (cpu - last) / (end - at) * 100);
                    initial = false;
                    Record("rss", process.WorkingSet64);
                    last = cpu;
                    at = end;
                    await Task.Delay(200);
                }
            }
            var watching = MonitorAsync();
            var requests = new List<Task>();
            for (int i = 0; i < rate * 20; i++)
            {
                var delay = TimeSpan.FromSeconds((double)i / rate) - clock.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay);
                requests.Add(RequestAsync(i));
            }
            await Task.WhenAll(requests);
            var finished = DateTimeOffset.UtcNow;
            Record("elapsed", Math.Max(20, clock.Elapsed.TotalSeconds));
            async Task<(JsonElement Status, string Version)> WaitAsync(Guid job)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                while (true)
                {
                    using var poll = await SendAsync(client, HttpMethod.Get, Root + "/matching-jobs/" + job, driver.AccessToken);
                    var status = await ReadAsync(poll, HttpStatusCode.OK);
                    if (status.GetProperty("state").GetString() is not ("Queued" or "Running"))
                        return (status, poll.Headers.ETag!.Tag);
                    await Task.Delay(200, timeout.Token);
                }
            }
            foreach (var job in jobs) await WaitAsync(job);
            await Task.Delay(500);
            monitor.Cancel();
            await watching;
            Assert.Empty(pending);
            meter.Dispose();
            Record("startUnixMs", started.ToUnixTimeMilliseconds());
            Record("endUnixMs", finished.ToUnixTimeMilliseconds());
            Assert.Equal(rate * 20, samples["http"].Count);
            if (!samples.ContainsKey("passes.Partial.DailyCreditBudget"))
                Assert.Contains(samples["pageSize"], size => size > 0);
            Assert.NotEmpty(samples["inserted"]);
            foreach (var job in jobs)
            {
                var (before, etag) = await WaitAsync(job);
                if (before.GetProperty("state").GetString() != "Partial") continue;
                string url = Root + "/matching-jobs/" + job;
                using var resume = await SendAsync(client, HttpMethod.Post, url + "/continue", driver.AccessToken,
                    key: "resume-" + job, version: etag);
                await ReadAsync(resume, HttpStatusCode.Accepted);
                var (after, _) = await WaitAsync(job);
                Record("continued." + after.GetProperty("state").GetString(),
                    after.GetProperty("processed").GetInt32() - before.GetProperty("processed").GetInt32());
                break;
            }
            await using var lag = db.CreateCommand("""
                SELECT 1000*extract(epoch FROM published_at-created_at)::float8 FROM platform.outbox
                WHERE created_at BETWEEN @from AND @until AND published_at IS NOT NULL
                """);
            lag.Parameters.AddWithValue("from", started);
            lag.Parameters.AddWithValue("until", finished);
            await using var reader = await lag.ExecuteReaderAsync();
            while (await reader.ReadAsync()) Record("outbox", reader.GetDouble(0));
            long creditsAfter = (long)await cache.HashGetAsync($"waycargo:routing:geoapify:{prefix}:budget", "credits");
            Record("creditsBefore", creditsBefore);
            Record("creditsAfter", creditsAfter);
            await File.WriteAllTextAsync(Path.Combine(directory, label + ".json"), JsonSerializer.Serialize(samples));
            phase++;
        }
        await worker.StopAsync();
        await api.StopAsync();
    }

    private sealed class DescriptionReplay : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(120, ct);
            return new(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith("/oauth", StringComparison.Ordinal)
                    ? JsonContent.Create(new { access_token = "synthetic", expires_at = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds() })
                    : JsonContent.Create(new { choices = new[] { new { message = new { role = "assistant", content = "Мебель" }, finish_reason = "stop" } } })
            };
        }
    }
}
