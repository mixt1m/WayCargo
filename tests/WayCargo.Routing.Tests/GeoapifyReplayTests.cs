using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Routing.Infrastructure;

namespace WayCargo.Routing.Tests;

public sealed class GeoapifyReplayTests
{
    internal static readonly Point A = new(54, 101);
    internal static readonly Point B = new(54, 101.2);
    internal static readonly TruckProfile Truck = new(new(8_000, 2_500, 4_100), 22_000, "truck-v1");

    [Fact]
    public async Task Address_requests_preserve_poi_and_admin_disagreement()
    {
        using var replay = new Replay(async (request, ct) =>
        {
            await Task.Yield();
            var uri = request.RequestUri!;
            var query = QueryHelpers.ParseQuery(uri.Query);
            Assert.Equal("ru", query["lang"]);
            Assert.Equal("json", query["format"]);
            if (uri.AbsolutePath.EndsWith("/reverse", StringComparison.Ordinal))
            {
                Assert.Equal("54", query["lat"]);
                Assert.Equal("101", query["lon"]);
                return Fixture("reverse-inconsistent-region");
            }

            Assert.Equal("countrycode:ru", query["filter"]);
            Assert.Equal("example & text", query["text"]);
            return Fixture(uri.AbsolutePath.EndsWith("/autocomplete", StringComparison.Ordinal)
                ? "autocomplete-poi" : "geocode");
        });
        var provider = Provider(replay);
        Assert.Empty(await provider.SuggestAsync("x", 5, default));
        Assert.Equal(0, replay.Calls);
        var poi = Assert.Single(await provider.SuggestAsync("example & text", 5, default));
        Assert.Equal("amenity", poi.Kind);
        var forward = Assert.Single(await provider.SearchAsync("example & text", 5, default));
        var reverse = await provider.ReverseAsync(A, default);
        Assert.NotNull(reverse);
        Assert.Equal(A, forward.Point);
        Assert.Equal(forward.Point, reverse.Point);
        Assert.NotEqual(forward.Region, reverse.Region);
        Assert.NotEqual(forward.ProviderPlaceId, reverse.ProviderPlaceId);
        Assert.Equal("Asia/Irkutsk", forward.TimeZoneId);
        Assert.Equal(1d, forward.Confidence);
    }

    [Fact]
    public async Task Reverse_outside_country_has_no_candidate()
    {
        using var replay = Reply("""{"results":[{"country_code":"kz"}]}""");
        Assert.Null(await Provider(replay).ReverseAsync(A, default));
    }

    [Theory]
    [InlineData(2, 1, 13_800L, 1120L, true)]
    [InlineData(4, 3, 25_301L, 1851L, null)]
    public async Task Route_sends_ordered_stopovers_and_retains_totals_and_lines(int stopCount, int legs,
        long distance, long seconds, bool? toll)
    {
        Point[] stops = [A, new(54, 101.1), new(54.1, 101.1), new(54.1, 101.2)];
        using var replay = new Replay((request, _) =>
        {
            Assert.Equal("/v1/routing", request.RequestUri!.AbsolutePath);
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            Assert.Equal(stopCount == 2 ? "54,101|54,101.1" : "54,101|54,101.1|54.1,101.1|54.1,101.2",
                query["waypoints"]);
            Assert.Equal("truck", query["mode"]);
            Assert.Equal("stopover", query["intermediate_waypoint_mode"]);
            Assert.Equal("false", query["optimize_stops"]);
            Assert.Equal("admin_areas", query["details"]);
            Assert.Equal("free_flow", query["traffic"]);
            return Task.FromResult(Fixture($"routing-{stopCount}-stops"));
        });
        var route = await Provider(replay).RouteAsync(new([.. stops.Take(stopCount)], Truck), default);
        Assert.Equal(legs, route.Legs.Length);
        Assert.Equal(legs, route.Lines.Length);
        Assert.Equal(A, route.Lines[0][0]);
        Assert.Equal(new Leg(distance, seconds), route.Total);
        Assert.Equal(toll, route.HasToll);
        Assert.Null(route.KnownTollCost);
        Assert.Equal(Territory.Unknown, route.Territory);
        Assert.Contains("DomesticRouteUnconfirmed", route.Warnings);
        Assert.Contains("TruckLengthAndWidthNotVerified", route.Warnings);
        Assert.Equal("geoapify/1/truck", route.ProviderRevision);
    }

    [Theory]
    [InlineData("matrix-asymmetric", 14_100, 15_200)]
    [InlineData("matrix-missing-cell", null, null)]
    public async Task Matrix_uses_directed_pairs_and_unknown_cells(string fixture, int? ab, int? ba)
    {
        using var replay = new Replay(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/routematrix", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            Assert.Equal("truck", body.GetProperty("mode").GetString());
            Assert.Equal("free_flow", body.GetProperty("traffic").GetString());
            Assert.Equal(101.2, body.GetProperty("sources")[1].GetProperty("location")[0].GetDouble());
            Assert.Equal(54, body.GetProperty("targets")[0].GetProperty("location")[1].GetDouble());
            return Fixture(fixture);
        });
        var cells = await Provider(replay).MatrixAsync(new([A, B], [A, B], Truck), default);
        Assert.Equal(4, cells.Length);
        Assert.Equal(new Cell(0, 0, new(0, 0)), cells[0]);
        Assert.Equal((long?)ab, cells[1].Estimate?.DistanceMeters);
        Assert.Equal((long?)ba, cells[2].Estimate?.DistanceMeters);
    }

    [Theory]
    [InlineData("""{"source_index":0,"target_index":0,"distance":1,"time":1}""")]
    [InlineData("""{"source_index":3,"target_index":0,"distance":1,"time":1}""")]
    public async Task Matrix_rejects_duplicate_and_out_of_range_indices(string cell)
    {
        using var replay = Reply("{\"sources_to_targets\":[[{\"source_index\":0,\"target_index\":0,\"distance\":0,\"time\":0}," + cell + "]]}");
        var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            Provider(replay).MatrixAsync(new([A, B], [A, B], Truck), default));
        Assert.Equal(ErrorCodes.InvalidProviderResponse, failure.Code);
    }

    [Theory]
    [InlineData("ru", Territory.DomesticConfirmed)]
    [InlineData("kz", Territory.ForeignDetected)]
    public async Task Route_applies_whole_route_country_evidence_and_ferry(string country, Territory expected)
    {
        var routeJson = FixtureNode("routing-2-stops");
        var properties = routeJson["features"]![0]!["properties"]!;
        properties["country_code"] = new JsonArray(country);
        properties["ferry"] = true;
        using var replay = Reply(routeJson.ToJsonString());
        var route = await Provider(replay).RouteAsync(new([A, B], Truck), default);
        Assert.Equal(expected, route.Territory);
        Assert.Contains("Ferry", route.Warnings);
    }

    [Fact]
    public async Task Large_geometry_round_trips_through_cache_in_full()
    {
        var payload = FixtureNode("routing-2-stops");
        var line = new JsonArray();
        for (int i = 0; i < 12_000; i++)
        {
            line.Add(new JsonArray(101 + i / 100_000d, 54));
        }

        payload["features"]![0]!["geometry"]!["coordinates"] = new JsonArray(line);
        using var replay = Reply(payload.ToJsonString());
        var state = new MemoryState();
        var provider = Provider(replay, OptionsForTest(cache: true), state);
        RouteResult original = await provider.RouteAsync(new([A, B], Truck), default);
        RouteResult cached = await provider.RouteAsync(new([A, B], Truck), default);
        Assert.Equal(12_000, cached.Lines[0].Length);
        Assert.Equal(original.Lines[0].AsEnumerable(), cached.Lines[0].AsEnumerable());
        Assert.Equal(1, replay.Calls);
        await provider.RouteAsync(new([B, A], Truck), default);
        await provider.RouteAsync(new([B, A], Truck with { Revision = "new" }), default);
        Assert.Equal(3, replay.Calls);
    }

    [Fact]
    public async Task Routing_cache_uses_canonical_coordinates_and_the_full_vehicle_profile()
    {
        using var replay = new Replay((_, _) => Task.FromResult(Fixture("routing-2-stops")));
        var state = new MemoryState();
        var options = OptionsForTest(cache: true);
        var provider = Provider(replay, options, state);
        RouteRequest request = new([new(-0d, 101), B], Truck);
        await provider.RouteAsync(request, default);
        await provider.RouteAsync(new([new(0d, 101), B], Truck with { GrossKg = 22_000.00m }), default);
        Assert.Equal(1, replay.Calls);
        Assert.Equal(1, state.Reserved);
        await provider.RouteAsync(request with { Profile = Truck with { GrossKg = 21_500 } }, default);
        await provider.RouteAsync(request with { Profile = Truck with { Exterior = new(7_500, 2_500, 4_100) } }, default);
        await provider.RouteAsync(request with { Stops = [A, B] }, default);
        await provider.RouteAsync(request with { Stops = [B, A] }, default);
        Assert.Equal(5, replay.Calls);
        Assert.Equal(5, state.Reserved);

        var fresh = Provider(replay, OptionsForTest(), state);
        await fresh.RouteAsync(request, default);
        Assert.Equal(6, replay.Calls);
        Assert.Equal(6, state.Reserved);
    }

    [Fact]
    public async Task Matrix_cache_preserves_direction_and_does_not_store_errors()
    {
        var options = OptionsForTest(cache: true);
        options.MaxRetries = 0;
        using var replay = new Replay((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            "matrix-asymmetric");
        var state = new MemoryState();
        var provider = Provider(replay, options, state);
        MatrixRequest request = new([A, B], [B, A], Truck);
        await Assert.ThrowsAsync<ContractFailure>(() => provider.MatrixAsync(request, default));
        var recovered = await provider.MatrixAsync(request, default);
        Assert.Equal(recovered.AsEnumerable(), await provider.MatrixAsync(request, default));
        Assert.Equal(2, replay.Calls);
        Assert.Equal(8, state.Reserved);
        await provider.MatrixAsync(new(request.Targets, request.Sources, request.Profile), default);
        Assert.Equal(3, replay.Calls);
        Assert.Equal(12, state.Reserved);
    }

    [Fact]
    public async Task Retry_after_outside_budget_returns_quota_error()
    {
        var fixture = FixtureNode("http-429");
        using var replay = new Replay((_, _) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)(int)fixture["status"]!)
                { Content = new StringContent(fixture["body"]!.ToJsonString()) };
            response.Headers.RetryAfter = RetryConditionHeaderValue.Parse((string)fixture["headers"]!["Retry-After"]!);
            return Task.FromResult(response);
        });
        var options = OptionsForTest();
        options.MaxRetryDelay = TimeSpan.FromMilliseconds(50);
        var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            Provider(replay, options).SuggestAsync("test", 5, default));
        Assert.Equal(ErrorCodes.QuotaExceeded, failure.Code);
        Assert.Equal(RoutingFailureReasons.ProviderRateLimit, failure.Reason);
        Assert.Equal(1, replay.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Retry_reserves_credits_per_attempt_and_stops_after_success(HttpStatusCode status)
    {
        using var replay = new Replay((_, _) => Task.FromResult(new HttpResponseMessage(status)
            { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero) } }), "geocode");
        var state = new MemoryState();
        Assert.Single(await Provider(replay, state: state).SearchAsync("test", 1, default));
        Assert.Equal(2, state.Reserved);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1000, false)]
    public async Task Redis_rate_limit_can_still_require_waiting_after_the_first_delay(int remainingMilliseconds,
        bool admitsRequest)
    {
        using var replay = new Replay((_, _) => Task.FromResult(Fixture("geocode")));
        var state = new MemoryState(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(remainingMilliseconds));
        var options = OptionsForTest();
        options.MaxRetryDelay = TimeSpan.FromMilliseconds(500);
        var provider = Provider(replay, options, state);

        if (admitsRequest)
        {
            Assert.Single(await provider.SearchAsync("test", 1, default));
            Assert.Equal(1, state.Reserved);
            Assert.Equal(1, replay.Calls);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<ContractFailure>(() => provider.SearchAsync("test", 1, default));
            Assert.Equal(ErrorCodes.QuotaExceeded, failure.Code);
            Assert.Equal(RoutingFailureReasons.RequestRateLimit, failure.Reason);
            Assert.Equal(0, state.Reserved);
            Assert.Equal(0, replay.Calls);
        }
    }

    [Fact]
    public async Task Timeout_and_caller_cancellation_are_distinct()
    {
        using var replay = new Replay(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        });
        var options = OptionsForTest();
        options.Timeout = TimeSpan.FromMilliseconds(100);
        var provider = Provider(replay, options);
        var failure = await Assert.ThrowsAsync<ContractFailure>(() => provider.SearchAsync("test", 1, default));
        Assert.Equal(ErrorCodes.ProviderUnavailable, failure.Code);
        Assert.Equal(RoutingFailureReasons.ProviderTimeout, failure.Reason);
        using var caller = new CancellationTokenSource();
        var inFlight = provider.SearchAsync("test", 1, caller.Token);
        Assert.Equal(2, replay.Calls);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight);
    }

    [Theory]
    [InlineData("{", ErrorCodes.InvalidProviderResponse)]
    [InlineData("""{"type":"FeatureCollection","features":[]}""", ErrorCodes.NoRoute)]
    public async Task Invalid_payload_and_no_route_are_distinct(string json, string expected)
    {
        using var replay = Reply(json);
        var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            Provider(replay).RouteAsync(new([A, B], Truck), default));
        Assert.Equal(expected, failure.Code);
    }

    [Fact]
    public async Task Bounds_and_unsupported_truck_are_validated_before_http()
    {
        using var replay = Reply("{}");
        var options = OptionsForTest();
        options.MaxMatrixCells = 3;
        var provider = Provider(replay, options);
        Assert.Equal(ErrorCodes.InvalidInput, (await Assert.ThrowsAsync<ContractFailure>(() =>
            provider.MatrixAsync(new([A, B], [A, B], Truck), default))).Code);
        Assert.Equal(ErrorCodes.UnsupportedProfile, (await Assert.ThrowsAsync<ContractFailure>(() =>
            provider.RouteAsync(new([A, B], Truck with { GrossKg = 22_001 }), default))).Code);
        Assert.Equal(0, replay.Calls);
    }

    [Fact]
    public async Task Reply_body_and_geometry_are_bounded()
    {
        using var replay = Reply(new string(' ', 1025));
        var options = OptionsForTest();
        options.MaxResponseBytes = 1024;
        var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            Provider(replay, options).SearchAsync("test", 1, default));
        Assert.Equal(ErrorCodes.InvalidProviderResponse, failure.Code);

        using var routeReplay = new Replay((_, _) => Task.FromResult(Fixture("routing-4-stops")));
        options.MaxResponseBytes = 8192;
        options.MaxGeometryPoints = 5;
        failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            Provider(routeReplay, options).RouteAsync(new([A, A, B, B], Truck), default));
        Assert.Equal(ErrorCodes.InvalidProviderResponse, failure.Code);
    }

    private static Replay Reply(string json) => new((_, _) => Task.FromResult(Response(json)));
    private static HttpResponseMessage Fixture(string name) => Response(File.ReadAllText(FixturePath(name)));
    private static JsonNode FixtureNode(string name) => JsonNode.Parse(File.ReadAllText(FixturePath(name)))!;
    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Replay", name + ".json");
    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    internal static GeoapifyOptions OptionsForTest(bool cache = false) => new()
    {
        ApiKey = "replay-placeholder", RequestsPerSecond = 10, DailyCreditBudget = 100,
        CacheTtl = cache ? TimeSpan.FromMinutes(1) : TimeSpan.Zero
    };

    private static GeoapifyProvider Provider(Replay replay, GeoapifyOptions? options = null, IGeoapifyState? state = null)
    {
        var settings = Options.Create(options ?? OptionsForTest());
        return new(new(replay, settings, state ?? new MemoryState(), TimeProvider.System), settings);
    }

    private sealed class Replay(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        string? subsequentFixture = null) : HttpMessageHandler, IHttpClientFactory
    {
        internal int Calls { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false)
        {
            BaseAddress = new("https://replay.invalid")
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Calls > 1 && subsequentFixture is not null
                ? Task.FromResult(Fixture(subsequentFixture)) : send(request, cancellationToken);
        }
    }

    private sealed class MemoryState(params TimeSpan[] delays) : IGeoapifyState
    {
        private readonly Dictionary<string, byte[]> cache = [];
        private readonly Queue<TimeSpan> waits = new(delays);
        internal int Reserved { get; private set; }

        public Task<byte[]?> ReadAsync(string key, CancellationToken ct) => Task.FromResult(cache.GetValueOrDefault(key));

        public Task WriteAsync(string key, byte[] value, CancellationToken ct)
        {
            cache[key] = value;
            return Task.CompletedTask;
        }

        public Task<TimeSpan> ReserveAsync(int credits, CancellationToken ct)
        {
            if (waits.TryDequeue(out var wait))
                return Task.FromResult(wait);
            Reserved += credits;
            return Task.FromResult(TimeSpan.Zero);
        }

        public Task ChargeAsync(int credits, CancellationToken ct) => Task.CompletedTask;

        public Task DeferAsync(TimeSpan delay, bool rateLimited, CancellationToken ct) => Task.CompletedTask;
    }
}
