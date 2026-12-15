using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using StackExchange.Redis;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Platform.Tests;

public sealed class ApiCompositionTheoryAttribute : TheoryAttribute
{
    public ApiCompositionTheoryAttribute() => Skip = new ApiCompositionFactAttribute().Skip;
}

public sealed partial class ApiCompositionTests
{
    [ApiCompositionFact]
    public async Task MatchingHostsShareCompletedRoutesAndReserveCreditsForColdRequestsOnly()
    {
        string replayScope = "r071-cache-" + Guid.NewGuid().ToString("N");
        string redisKey = $"waycargo:routing:geoapify:{replayScope}:budget";
        int apiCalls = 0;
        int workerCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(new Mailbox(), certificate, replayScope: replayScope,
            onGeoapifyCall: () => Interlocked.Increment(ref apiCalls));
        await using var worker = BuildWorker(replayScope: replayScope, replayOverride: async (_, ct) =>
        {
            Interlocked.Increment(ref workerCalls);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return null;
        });
        var apiRouting = app.Services.GetRequiredService<IRoutingProvider>();
        var workerRouting = worker.Services.GetRequiredService<IRoutingProvider>();
        var redis = app.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        RouteRequest request = new([new(54, 101), new(54, 101.2)], new(new(4500, 2200, 2500), 3500, "test"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var first = workerRouting.RouteAsync(request, timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            var second = await apiRouting.RouteAsync(request, timeout.Token);
            Assert.Equal(1, Volatile.Read(ref apiCalls));
            Assert.Equal(1, Volatile.Read(ref workerCalls));
            Assert.Equal(2, (long)await redis.HashGetAsync(redisKey, "credits"));
            release.TrySetResult();
            Assert.Equal(second.Total, (await first).Total);
            Assert.Equal(second.Total, (await workerRouting.RouteAsync(request, timeout.Token)).Total);
            Assert.Equal(second.Total, (await apiRouting.RouteAsync(request, timeout.Token)).Total);
            Assert.Equal(1, Volatile.Read(ref apiCalls));
            Assert.Equal(1, Volatile.Read(ref workerCalls));
            Assert.Equal(2, (long)await redis.HashGetAsync(redisKey, "credits"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [ApiCompositionTheory]
    [InlineData("429", RoutingFailureReasons.ProviderRateLimit, 4)]
    [InlineData("local-rate", RoutingFailureReasons.RequestRateLimit, 3)]
    [InlineData("503", ErrorCodes.ProviderUnavailable, 5)]
    [InlineData("timeout", RoutingFailureReasons.ProviderTimeout, 4)]
    [InlineData("changed-input", ErrorCodes.ProviderUnavailable, 5)]
    [InlineData("deadline", "Deadline", 4)]
    public async Task MatchingWorkerPreservesItsCheckpointAcrossInterruptedPasses(string fault, string reason, int failedCalls)
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        string replayScope = "r071-recovery-" + Guid.NewGuid().ToString("N");
        string redisKey = $"waycargo:routing:geoapify:{replayScope}:budget";
        await using var app = await StartAsync(mail, certificate, replayScope: replayScope);
        var database = app.Services.GetRequiredService<NpgsqlDataSource>();
        var redis = app.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        using var client = CreateClient(app, certificate);
        await using var scope = app.Services.CreateAsyncScope();
        var (driver, tripId, firstCargo, secondCargo) = await PrepareMatchingRecoveryAsync(client, mail, scope.ServiceProvider);
        int calls = 0;
        int faultActive = 1;
        await using var worker = CreateWorker();
        await worker.StartAsync();
        foreach (var id in new[] { firstCargo, secondCargo })
            await EventuallyAsync(ct => ScalarAsync<bool>(database,
                "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", id, ct));

        string tripPath = Root + $"/trips/{tripId}";
        using var start = await SendAsync(client, HttpMethod.Post, tripPath + "/matching-jobs", driver.AccessToken, key: "recovery-start");
        Guid job = (await ReadAsync(start, HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
        string path = Root + $"/matching-jobs/{job}";
        await WaitForAsync("Partial", reason);
        using var saved = await SendAsync(client, HttpMethod.Get, path + "/recommendations", driver.AccessToken);
        var previous = Assert.Single((await ReadAsync(saved, HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
        Assert.Equal(firstCargo, previous.GetProperty("cargoId").GetGuid());
        Assert.Equal(failedCalls, Volatile.Read(ref calls));

        if (fault == "changed-input")
        {
            using var current = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
            using var changed = await SendAsync(client, HttpMethod.Patch, tripPath + "/search-radius", driver.AccessToken,
                JsonContent.Create(new { searchRadiusKm = 2 }), key: "recovery-change-radius", version: current.Headers.ETag!.Tag);
            await ReadAsync(changed, HttpStatusCode.OK);
            await WaitForAsync("Failed", ErrorCodes.StaleVersion);
            await ContinueAsync("recovery-stale", assertRejected: true);
            using var results = await SendAsync(client, HttpMethod.Get, path + "/recommendations", driver.AccessToken);
            Assert.Empty((await ReadAsync(results, HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
            Assert.Equal(failedCalls, Volatile.Read(ref calls));
            return;
        }

        if (fault == "deadline")
        {
            await ContinueAsync("recovery-budget-retry");
            await WaitForAsync("Partial", "Deadline", processed: 2);
            await ContinueAsync("recovery-after-skipped-candidate");
            var terminal = await WaitForAsync("Partial", "CandidateDeadline", processed: 2);
            Assert.Equal("{}", terminal.GetProperty("rejected").GetRawText());
            await ContinueAsync("recovery-terminal", assertRejected: true);
            Assert.Equal(failedCalls + 1, Volatile.Read(ref calls));
        }
        else
        {
            await WaitForAsync("Partial", reason, processed: 1);
            if (fault is "429" or "local-rate")
            {
                var before = (long)await redis.HashGetAsync(redisKey, "credits");
                await ContinueAsync("recovery-still-throttled");
                await WaitForAsync("Partial", reason, processed: 1);
                Assert.Equal(failedCalls, Volatile.Read(ref calls));
                Assert.Equal(before, (long)await redis.HashGetAsync(redisKey, "credits"));
                if (fault == "429")
                {
                    var retryUntil = (long)await redis.HashGetAsync(redisKey, "retry_until");
                    Assert.True(retryUntil > await RedisMillisecondsAsync());
                    await EventuallyAsync(async _ => await RedisMillisecondsAsync() >= retryUntil);
                }
                else await redis.HashDeleteAsync(redisKey, "next");
            }
            Interlocked.Exchange(ref faultActive, 0);
            await using var restartedWorker = fault == "timeout" ? CreateWorker() : null;
            if (restartedWorker is not null)
            {
                await worker.StopAsync();
                await restartedWorker.StartAsync();
            }
            await ContinueAsync("recovery-resume");
            await WaitForAsync("Completed", null, processed: 2);
            Assert.Equal(failedCalls + 3, Volatile.Read(ref calls));
            await ContinueAsync("recovery-already-completed", assertRejected: true);
        }

        using var resumed = await SendAsync(client, HttpMethod.Get, path + "/recommendations", driver.AccessToken);
        var items = (await ReadAsync(resumed, HttpStatusCode.OK)).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(fault == "deadline" ? 1 : 2, items.Length);
        Assert.Equal(previous.GetProperty("id").GetGuid(),
            Assert.Single(items, item => item.GetProperty("cargoId").GetGuid() == firstCargo).GetProperty("id").GetGuid());
        if (fault != "deadline") Assert.Single(items, item => item.GetProperty("cargoId").GetGuid() == secondCargo);

        WebApplication CreateWorker() =>
            BuildWorker(replayScope: replayScope, replayOverride: ReplayAsync, configure: config =>
            {
                config["Geoapify:RequestsPerSecond"] = "1000";
                config["Geoapify:MaxRetryDelay"] = "00:00:00.500";
                if (fault == "timeout") config["Geoapify:Timeout"] = "00:00:01";
                if (fault == "deadline") config["Matching:PassBudget:DeadlineSeconds"] = "2";
            });

        async Task<HttpResponseMessage?> ReplayAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int attempt = Interlocked.Increment(ref calls);
            if (attempt <= 3 || Volatile.Read(ref faultActive) == 0)
            {
                if (attempt == 3 && fault == "local-rate")
                    await redis.HashSetAsync(redisKey, "next", await RedisMillisecondsAsync() + 60_000);
                return null;
            }
            Assert.Equal("/v1/routematrix", request.RequestUri!.AbsolutePath);
            if (fault is "timeout" or "deadline") await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return fault == "429"
                ? new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4)) } }
                : new(HttpStatusCode.ServiceUnavailable);
        }

        async Task<long> RedisMillisecondsAsync()
        {
            var now = (RedisResult[])(await redis.ExecuteAsync("TIME"))!;
            return (long)now[0] * 1000 + (long)now[1] / 1000;
        }

        async Task<JsonElement> WaitForAsync(string state, string? expectedReason, int? processed = null)
        {
            JsonElement status = default;
            await EventuallyAsync(async _ =>
            {
                using var response = await SendAsync(client, HttpMethod.Get, path, driver.AccessToken);
                status = await ReadAsync(response, HttpStatusCode.OK);
                return status.GetProperty("state").GetString() == state &&
                    (processed is null || status.GetProperty("processed").GetInt32() == processed) &&
                    (!status.TryGetProperty("reason", out var currentReason) ? expectedReason is null :
                        currentReason.GetString() == expectedReason);
            });
            return status;
        }

        async Task ContinueAsync(string key, bool assertRejected = false)
        {
            using var current = await SendAsync(client, HttpMethod.Get, path, driver.AccessToken);
            using var response = await SendAsync(client, HttpMethod.Post, path + "/continue", driver.AccessToken,
                key: key, version: current.Headers.ETag!.Tag);
            await ReadAsync(response, assertRejected ? HttpStatusCode.Conflict : HttpStatusCode.Accepted);
        }
    }
}
