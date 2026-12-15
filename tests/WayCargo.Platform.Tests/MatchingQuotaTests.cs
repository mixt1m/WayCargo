using System.Net;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using StackExchange.Redis;

using WayCargo.Cargo.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Presentation;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Platform.Tests;

public sealed partial class ApiCompositionTests
{
    [ApiCompositionFact]
    public async Task MatchingExplainsDailyCreditExhaustionAndContinuesFromItsCheckpoint()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        string replayScope = "r07-quota-" + Guid.NewGuid().ToString("N");
        int calls = 0;
        await using var app = await StartAsync(mail, certificate, replayScope: replayScope);
        await using var worker = BuildWorker(() => Interlocked.Increment(ref calls), replayScope);
        using var client = CreateClient(app, certificate);
        await using var scope = app.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        string budget = $"waycargo:routing:geoapify:{replayScope}:budget";

        var (driver, tripId, firstCargo, secondCargo) = await PrepareMatchingRecoveryAsync(client, mail, scope.ServiceProvider);
        await worker.StartAsync();
        await EventuallyAsync(ct => ScalarAsync<bool>(database, "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", firstCargo, ct));
        await EventuallyAsync(ct => ScalarAsync<bool>(database, "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", secondCargo, ct));

        long today = (long)await redis.HashGetAsync(budget, "day");
        await redis.HashSetAsync(budget, "credits", 997);
        using var start = await SendAsync(client, HttpMethod.Post, Root + $"/trips/{tripId}/matching-jobs", driver.AccessToken, key: "quota-start");
        var job = (await ReadAsync(start, HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
        string path = Root + $"/matching-jobs/{job}";
        await WaitForStateAsync("Partial");
        using var zero = await SendAsync(client, HttpMethod.Get, path, driver.AccessToken);
        var exhausted = await ReadAsync(zero, HttpStatusCode.OK);
        Assert.Equal(RoutingFailureReasons.DailyCreditBudget, exhausted.GetProperty("reason").GetString());
        Assert.Equal(0, exhausted.GetProperty("processed").GetInt32());
        Assert.Equal(0, Volatile.Read(ref calls));

        // Give the first cargo room for 6 + 4 matrix credits and 3 routing credits.
        // The next directed matrix costs 6, so 997 credits still blocks before a second cargo's HTTP call.
        await redis.HashSetAsync(budget, "credits", 984);
        await ContinueAsync(zero, "quota-first-continue");
        await WaitForStateAsync("Partial");
        using var partial = await SendAsync(client, HttpMethod.Get, path, driver.AccessToken);
        var status = await ReadAsync(partial, HttpStatusCode.OK);
        Assert.Equal(RoutingFailureReasons.DailyCreditBudget, status.GetProperty("reason").GetString());
        Assert.Equal(1, status.GetProperty("processed").GetInt32());
        Assert.Equal(997, (long)await redis.HashGetAsync(budget, "credits"));
        Assert.Equal(3, Volatile.Read(ref calls));
        using var saved = await SendAsync(client, HttpMethod.Get, path + "/recommendations", driver.AccessToken);
        var previous = Assert.Single((await ReadAsync(saved, HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
        Assert.Equal(firstCargo, previous.GetProperty("cargoId").GetGuid());

        await redis.HashSetAsync(budget, "day", today - 1);
        await ContinueAsync(partial, "quota-continue-next-day");
        await WaitForStateAsync("Completed");
        using var resumed = await SendAsync(client, HttpMethod.Get, path + "/recommendations", driver.AccessToken);
        var results = await ReadAsync(resumed, HttpStatusCode.OK);
        Assert.Equal(2, results.GetProperty("totalCount").GetInt32());
        var items = results.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(previous.GetProperty("id").GetGuid(),
            Assert.Single(items, item => item.GetProperty("cargoId").GetGuid() == firstCargo).GetProperty("id").GetGuid());
        Assert.Single(items, item => item.GetProperty("cargoId").GetGuid() == secondCargo);

        using var metricsClient = new HttpClient { BaseAddress = new Uri(worker.Urls.Single()) };
        var metrics = await metricsClient.GetStringAsync("/metrics");
        Assert.Contains("waycargo_matching_stage_duration", metrics, StringComparison.Ordinal);
        Assert.Contains("waycargo_routing_reserved_credits", metrics, StringComparison.Ordinal);
        Assert.Contains("reason=\"DailyCreditBudget\"", metrics, StringComparison.Ordinal);
        Assert.DoesNotContain(job.ToString("D"), metrics, StringComparison.Ordinal);

        Task WaitForStateAsync(string expected) => EventuallyAsync(async _ =>
        {
            using var response = await SendAsync(client, HttpMethod.Get, path, driver.AccessToken);
            return (await ReadAsync(response, HttpStatusCode.OK)).GetProperty("state").GetString() == expected;
        });

        async Task ContinueAsync(HttpResponseMessage statusResponse, string key)
        {
            using var resume = await SendAsync(client, HttpMethod.Post, path + "/continue", driver.AccessToken,
                key: key, version: statusResponse.Headers.ETag!.Tag);
            await ReadAsync(resume, HttpStatusCode.Accepted);
        }
    }

    private static async Task<(SessionResponse Driver, Guid Trip, Guid FirstCargo, Guid SecondCargo)>
        PrepareMatchingRecoveryAsync(HttpClient client, Mailbox mail, IServiceProvider services)
    {
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var admin = await SignInAdministratorAsync(client, services);
        var (cargo, trip) = SyntheticInput(Guid.Empty);
        // Use a different narrow corridor on reruns sharing the integration database.
        var (north, east) = (Random.Shared.NextDouble() * 8, Random.Shared.NextDouble() * 16);
        Place Shift(Place place) => place with { Location = new(place.Location.Latitude + north, place.Location.Longitude + east) };
        trip = trip with
        {
            SearchRadiusKm = 1,
            Stops = [.. trip.Stops.Select(stop => stop with { Visit = stop.Visit with { Place = Shift(stop.Visit.Place) } })]
        };
        cargo = cargo with
        {
            Pickup = cargo.Pickup with { Place = Shift(cargo.Pickup.Place) },
            Delivery = cargo.Delivery with { Place = Shift(cargo.Delivery.Place) }
        };
        var tripId = await PrepareCompetingTripAsync(client, driver, admin, trip);
        var firstCargo = await PublishCargoAsync(client, shipper, cargo);
        var pickup = cargo.Pickup.Place.Location;
        var secondPickup = cargo.Pickup.Place with { Location = new(pickup.Latitude + 0.001, pickup.Longitude) };
        var secondCargo = await PublishCargoAsync(client, shipper, cargo with
        {
            Pickup = cargo.Pickup with { Place = secondPickup, Window = cargo.Pickup.Window with { End = cargo.Pickup.Window.End.AddSeconds(1) } }
        }, "-second");
        return (driver, tripId, firstCargo, secondCargo);
    }
}
