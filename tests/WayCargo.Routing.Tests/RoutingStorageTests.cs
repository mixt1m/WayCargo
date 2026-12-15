using Microsoft.Extensions.Options;

using Npgsql;

using StackExchange.Redis;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Routing.Infrastructure;

using static WayCargo.Routing.Tests.GeoapifyReplayTests;

namespace WayCargo.Routing.Tests;

public sealed class RoutingStorageTests
{
    private static readonly RouteResult Route = new([[A, B]], [new(14_000, 1000)], new(14_000, 1000),
        Territory.Unknown, null, null, null, "geoapify/1/truck", null, []);

    [Fact]
    public void Nts_preserves_order_srid_and_coordinate_axes()
    {
        var shape = PostgisRouteGeometry.ToMultiLineString(Route);
        Assert.Equal(4326, shape.SRID);
        Assert.Equal(101, shape.Coordinates[0].X);
        Assert.Equal(54, shape.Coordinates[0].Y);
        Assert.Equal(101.2, shape.Coordinates[1].X);
    }

    [ExternalServiceFact("WAYCARGO_ROUTING_POSTGIS")]
    public async Task Postgis_corridor_is_measured_in_meters()
    {
        await using var source = NpgsqlDataSource.Create(
            Environment.GetEnvironmentVariable("WAYCARGO_ROUTING_POSTGIS")!);
        var spatial = new PostgisRouteGeometry(source);
        Assert.True(await spatial.IsWithinCorridorAsync(Route, new(54.001, 101.1), 200, default));
        Assert.False(await spatial.IsWithinCorridorAsync(Route, new(54.001, 101.1), 50, default));
        Assert.False(await spatial.IsWithinCorridorAsync(Route, new(55, 101.1), 25_000, default));
    }

    [ExternalServiceFact("WAYCARGO_ROUTING_REDIS")]
    public async Task Redis_shares_cache_and_atomically_enforces_budget_between_clients()
    {
        string address = Environment.GetEnvironmentVariable("WAYCARGO_ROUTING_REDIS")!;
        using var api = await ConnectionMultiplexer.ConnectAsync(address);
        using var worker = await ConnectionMultiplexer.ConnectAsync(address);
        var config = OptionsForTest(cache: true);
        config.BudgetScope = Guid.NewGuid().ToString("N");
        config.RequestsPerSecond = 1;
        config.DailyCreditBudget = 2;
        config.CacheTtl = TimeSpan.FromSeconds(1);
        var settings = Options.Create(config);
        var left = new RedisGeoapifyState(api, settings);
        var right = new RedisGeoapifyState(worker, settings);

        await left.WriteAsync("test", [1, 2, 3], default);
        Assert.Equal(new byte[] { 1, 2, 3 }, await right.ReadAsync("test", default));
        var results = await Task.WhenAll(left.ReserveAsync(1, default), right.ReserveAsync(1, default));
        Assert.Single(results, wait => wait == TimeSpan.Zero);
        Assert.Single(results, wait => wait > TimeSpan.Zero && wait <= TimeSpan.FromSeconds(1));
        await right.ChargeAsync(1, default);
        var exhausted = await Assert.ThrowsAsync<ContractFailure>(() => left.ReserveAsync(1, default));
        Assert.Equal(ErrorCodes.QuotaExceeded, exhausted.Code);
        Assert.Equal(RoutingFailureReasons.DailyCreditBudget, exhausted.Reason);

        var expiry = DateTime.UtcNow.AddSeconds(5);
        while (await right.ReadAsync("test", default) is not null && DateTime.UtcNow < expiry)
        {
            await Task.Delay(50);
        }
        Assert.Null(await left.ReadAsync("test", default));
    }

    [ExternalServiceFact("WAYCARGO_ROUTING_REDIS")]
    public async Task Redis_shares_retry_after_and_preserves_credit_headroom_for_distance()
    {
        string address = Environment.GetEnvironmentVariable("WAYCARGO_ROUTING_REDIS")!;
        using var api = await ConnectionMultiplexer.ConnectAsync(address);
        using var worker = await ConnectionMultiplexer.ConnectAsync(address);
        var config = OptionsForTest();
        config.BudgetScope = Guid.NewGuid().ToString("N");
        config.DailyCreditBudget = 10;
        config.DailyCreditHeadroom = 3;
        var options = Options.Create(config);
        var left = new RedisGeoapifyState(api, options);
        var right = new RedisGeoapifyState(worker, options);
        Assert.Equal(TimeSpan.Zero, await left.ReserveAsync(7, default));
        await left.DeferAsync(TimeSpan.FromSeconds(5), true, default);
        await right.DeferAsync(TimeSpan.FromSeconds(1), false, default);
        var blocked = await Assert.ThrowsAsync<ContractFailure>(() => right.ReserveAsync(1, default));
        Assert.Equal(RoutingFailureReasons.ProviderRateLimit, blocked.Reason);
        await right.ChargeAsync(3, default);

        string key = $"waycargo:routing:geoapify:{config.BudgetScope}:budget";
        var redis = api.GetDatabase();
        Assert.Equal(10, (long)await redis.HashGetAsync(key, "credits"));
        await redis.HashDeleteAsync(key, "retry_until");
        var exhausted = await Assert.ThrowsAsync<ContractFailure>(() => right.ReserveAsync(1, default));
        Assert.Equal(RoutingFailureReasons.DailyCreditBudget, exhausted.Reason);
    }

    private sealed class ExternalServiceFactAttribute : FactAttribute
    {
        public ExternalServiceFactAttribute(string variable)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            {
                Skip = $"Set {variable} to run this integration test.";
            }
        }
    }
}
