using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

using MongoDB.Bson;
using MongoDB.Driver;

using Npgsql;

using StackExchange.Redis;

using WayCargo.Api;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Cargo.Presentation;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Application;
using WayCargo.Documents.Infrastructure;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Presentation;
using WayCargo.Hosting.Messaging;
using WayCargo.Hosting.Projections;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;
using WayCargo.Orders.Presentation;
using WayCargo.Routing.Contracts.V1;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.TestKit;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;
using WayCargo.Tracking.Application;
using WayCargo.Worker;

namespace WayCargo.Platform.Tests;

public sealed class ApiCompositionFactAttribute : FactAttribute
{
    public ApiCompositionFactAttribute()
    {
        string[] required = ["Postgres", "Redis", "Mongo", "RabbitMq", "S3", "S3_ACCESS_KEY", "S3_SECRET_KEY"];
        if (required.Any(key => string.IsNullOrWhiteSpace(ApiCompositionTests.Setting(key))))
            Skip = "Configure WAYCARGO_API_TEST_* against the isolated migrated integration stack.";
    }
}

[Collection("API composition")]
public sealed partial class ApiCompositionTests
{
    private const string Password = "synthetic-password-42";
    private const string Root = "/api/v1";
    private const string Vehicles = Root + "/vehicles";
    private const string Spec = """
        {"bodyKind":"Box","interior":{"lengthMm":4000,"widthMm":2000,"heightMm":2000},
         "door":{"leftMm":0,"bottomMm":0,"widthMm":1800,"heightMm":1900},
         "maxPayloadKg":"1000","maxGrossKg":"3500","tareKg":"2500",
         "exterior":{"lengthMm":4500,"widthMm":2200,"heightMm":2500},
         "supports":[{"xmm":-300,"tareReactionKg":"1300","maxReactionKg":"2000"},
                     {"xmm":4000,"tareReactionKg":"1200","maxReactionKg":"2100"}],"operatingRange":null,"tags":[]}
        """;

    internal static string? Setting(string key) => Environment.GetEnvironmentVariable("WAYCARGO_API_TEST_" + key.ToUpperInvariant());

    [ApiCompositionFact]
    public async Task MatchingStartAndContinueShareAPerDriverLimitWithoutBlockingCancellation()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate,
            configure: config => config["Matching:JobPermitsPerMinute"] = "1");
        using var client = CreateClient(app, certificate);
        var first = await RegisterAsync(client, mail, BusinessRole.Driver);
        var second = await RegisterAsync(client, mail, BusinessRole.Driver);
        string start = Root + $"/trips/{Guid.NewGuid()}/matching-jobs";
        string job = Root + $"/matching-jobs/{Guid.NewGuid()}";
        using var initial = await SendAsync(client, HttpMethod.Post, start, first.AccessToken, key: "first");
        Assert.Equal(HttpStatusCode.NotFound, initial.StatusCode);
        using var limited = await SendAsync(client, HttpMethod.Post, job + "/continue", first.AccessToken,
            key: "resume", version: "\"1\"");
        Assert.Equal("QuotaExceeded", (await ReadAsync(limited, HttpStatusCode.TooManyRequests)).GetProperty("code").GetString());
        Assert.NotNull(limited.Headers.RetryAfter);
        using var cancel = await SendAsync(client, HttpMethod.Post, job + "/cancel", first.AccessToken,
            key: "cancel", version: "\"1\"");
        Assert.Equal(HttpStatusCode.NotFound, cancel.StatusCode);
        using var other = await SendAsync(client, HttpMethod.Post, start, second.AccessToken, key: "second");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [ApiCompositionFact]
    public async Task ProductionHostServesOpenApiAndUsesAuthoritativeIdentityAndModuleAdapters()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate);
        using var client = CreateClient(app, certificate);
        using var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var description = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = description.RootElement.GetProperty("paths");
        foreach (var route in new[] { "/auth/login", "/cargo", "/vehicles", "/trips", "/geo/search",
                     "/matching-jobs/{id}", "/trips/{id}/manual-recommendations/{cargoId}", "/manual-recommendations/{id}",
                     "/primary-cargo-calculations", "/primary-cargo-calculations/{id}",
                     "/transport-applications", "/orders/{id}/history", "/documents",
                     "/cargo/published/summary", "/cargo/{id}/published-details", "/cargo/{id}/published-details/reviews", "/orders/{id}/timeline",
                     "/orders/{orderId}/tracking/latest", "/notifications", "/drivers/{id}/reviews", "/disputes/{id}" })
            Assert.True(paths.TryGetProperty(Root + route, out _), route);
        Assert.True(paths.GetProperty(Root + "/geo/search").GetProperty("get").TryGetProperty("security", out _));
        var schemas = description.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.Equal("string", schemas.GetProperty("Money").GetProperty("properties").GetProperty("amount")
            .GetProperty("type").GetString());
        Assert.Contains(schemas.GetProperty("JobView").GetProperty("properties").GetProperty("state")
            .GetProperty("enum").EnumerateArray(), state => state.GetString() == "Partial");
        Assert.True(schemas.GetProperty("ProblemDetails").GetProperty("properties").TryGetProperty("traceId", out _));
        var form = paths.GetProperty(Root + "/documents").GetProperty("post").GetProperty("requestBody")
            .GetProperty("content").GetProperty("multipart/form-data").GetProperty("schema");
        Assert.Equal(3, form.GetProperty("required").GetArrayLength());
        Assert.Equal("binary", form.GetProperty("properties").GetProperty("file").GetProperty("format").GetString());
        Assert.True(paths.GetProperty(Root + "/auth/refresh").GetProperty("post").GetProperty("security")[0]
            .TryGetProperty("RefreshCookie", out _));
        Assert.Contains(paths.GetProperty(Root + "/orders/{id}/history").GetProperty("get")
            .GetProperty("parameters").EnumerateArray(), parameter => parameter.GetProperty("name").GetString() == "cursor");
        var approvalResponses = paths.GetProperty(Root + "/transport-applications/{id}/approve").GetProperty("post")
            .GetProperty("responses");
        Assert.True(approvalResponses.GetProperty("201").GetProperty("headers").TryGetProperty("Location", out _));
        Assert.False(approvalResponses.TryGetProperty("200", out _));
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        Assert.Same(services.GetRequiredService<ITripPlanPort>(), services.GetRequiredService<ITripOrderLifecyclePort>());
        Assert.Same(services.GetRequiredService<ITripPlanPort>(), services.GetRequiredService<ITripSnapshotReader>());
        Assert.Same(services.GetRequiredService<IOrderReadService>(), services.GetRequiredService<ITrackingAccessPolicy>());
        Assert.NotNull(services.GetRequiredService<IRecommendationRevalidator>());
        Assert.NotNull(services.GetRequiredService<IDocumentReader>());
        Assert.NotNull(services.GetRequiredService<ICargoAssignmentPort>());
        await services.GetRequiredService<IConnectionMultiplexer>().GetDatabase().PingAsync();
        await services.GetRequiredService<IMongoDatabase>().RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));

        using var invalid = await SendAsync(client, HttpMethod.Get, Root + "/users/me", jwt: "invalid-token");
        var error = await ReadAsync(invalid, HttpStatusCode.Unauthorized);
        Assert.Equal("Unauthorized", error.GetProperty("code").GetString());
        Assert.Equal(invalid.Headers.GetValues("X-Correlation-ID").Single(), error.GetProperty("traceId").GetString());

        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        using var geocoded = await SendAsync(client, HttpMethod.Get, Root + "/geo/search?text=Synthetic", jwt: driver.AccessToken);
        Assert.Equal(JsonValueKind.Array, (await ReadAsync(geocoded, HttpStatusCode.OK)).ValueKind);
        using var roleDenied = await SendAsync(client, HttpMethod.Get, Root + "/admin/orders", jwt: driver.AccessToken);
        await ReadAsync(roleDenied, HttpStatusCode.Forbidden);

        using var vehicle = await SendAsync(client, HttpMethod.Post, Vehicles, driver.AccessToken, Json(Spec), "vehicle");
        var vehicleId = (await ReadAsync(vehicle, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var vehiclePath = Vehicles + "/" + vehicleId;
        using var same = await SendAsync(client, HttpMethod.Post, Vehicles, driver.AccessToken, Json(Spec), "vehicle");
        Assert.Equal(vehicleId, (await ReadAsync(same, HttpStatusCode.Created)).GetProperty("id").GetGuid());
        var otherDriver = await RegisterAsync(client, mail, BusinessRole.Driver);
        using var hidden = await SendAsync(client, HttpMethod.Get, vehiclePath, otherDriver.AccessToken);
        await ReadAsync(hidden, HttpStatusCode.NotFound);

        var (cargo, trip) = SyntheticInput(vehicleId);
        var cargoId = await PublishCargoAsync(client, shipper, cargo);
        using var createdTrip = await SendAsync(client, HttpMethod.Post, Root + "/trips", driver.AccessToken,
            JsonContent.Create(trip, options: WireJson.Options), "trip");
        var tripId = (await ReadAsync(createdTrip, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var planPath = Root + $"/trips/{tripId}/plan";
        using var stale = await SendAsync(client, HttpMethod.Post, planPath, driver.AccessToken, key: "plan", version: "\"9\"");
        await ReadAsync(stale, HttpStatusCode.PreconditionFailed);
        using var beforeApproval = await SendAsync(client, HttpMethod.Post, planPath, driver.AccessToken, key: "plan", version: "\"1\"");
        await ReadAsync(beforeApproval, HttpStatusCode.Forbidden);
        var admin = await SignInAdministratorAsync(client, services);
        await ApproveDocumentAsync(client, driver, admin, "DriverLicense", driver.Profile.Id);
        await ApproveDocumentAsync(client, driver, admin, "VehicleDocument", vehicleId);
        using var planned = await SendAsync(client, HttpMethod.Post, planPath, driver.AccessToken, key: "plan", version: "\"1\"");
        Assert.Equal("Planned", (await ReadAsync(planned, HttpStatusCode.OK)).GetProperty("state").GetString());
        var otherTripId = await PrepareCompetingTripAsync(client, otherDriver, admin, trip);
        await using var worker = await StartWorkerAsync();
        await using var restartedWorker = BuildWorker();
        var deliveredOrder = await CheckApprovalAsync(client, services, worker, restartedWorker, certificate.Thumbprint, cargoId, tripId,
            otherTripId, shipper, driver, otherDriver, admin);
        await CheckMaintenanceAsync(client, services, cargo, shipper, driver, tripId);
        await CheckBrokerAsync(services, deliveredOrder);

        await using var fallbackApi = await StartAsync(mail, certificate,
            app.Configuration["Identity:Jwt:SigningKey"], mongoUnavailable: true);
        using var fallback = await SendAsync(client, HttpMethod.Get,
            new Uri(new Uri(fallbackApi.Urls.Single()), Root + $"/orders/{deliveredOrder}/timeline").AbsoluteUri,
            shipper.AccessToken);
        var timeline = (await ReadAsync(fallback, HttpStatusCode.OK)).GetProperty("items").EnumerateArray();
        Assert.Equal("Closed", timeline.Last().GetProperty("state").GetString());
        using var suspended = await SendAsync(client, HttpMethod.Post, Root + $"/admin/users/{otherDriver.Profile.Id}/suspend",
            admin.AccessToken, Json("""{"reason":"Synthetic suspension"}"""), "suspend",
            VersionETag.Format(otherDriver.Profile.Version));
        await ReadAsync(suspended, HttpStatusCode.OK);
        using var suspendedLookup = await SendAsync(client, HttpMethod.Get, Root + "/geo/search?text=Synthetic",
            otherDriver.AccessToken);
        Assert.Equal("AccountSuspended", (await ReadAsync(suspendedLookup, HttpStatusCode.Forbidden)).GetProperty("code").GetString());
    }

    [ApiCompositionFact]
    public async Task ManualRecommendationEntersTheExistingSubmissionAndApprovalFlow()
    {
        int calls = 0;
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        string cacheScope = "r071-approval-" + Guid.NewGuid().ToString("N");
        await using var app = await StartAsync(mail, certificate, onGeoapifyCall: () => Interlocked.Increment(ref calls),
            configure: config =>
            {
                config["Geoapify:BudgetScope"] = cacheScope;
                config["Geoapify:CacheTtl"] = "1.00:00:00";
            });
        using var client = CreateClient(app, certificate);
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var outsider = await RegisterAsync(client, mail, BusinessRole.Driver);
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NpgsqlDataSource>();
        var admin = await SignInAdministratorAsync(client, services);
        using var vehicle = await SendAsync(client, HttpMethod.Post, Vehicles, driver.AccessToken, Json(Spec), "manual-vehicle");
        var vehicleId = (await ReadAsync(vehicle, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApproveDocumentAsync(client, driver, admin, "DriverLicense", driver.Profile.Id);
        await ApproveDocumentAsync(client, driver, admin, "VehicleDocument", vehicleId);
        var (cargo, trip) = SyntheticInput(vehicleId);
        var cargoId = await PublishCargoAsync(client, shipper, cargo);
        using var created = await SendAsync(client, HttpMethod.Post, Root + "/trips", driver.AccessToken,
            JsonContent.Create(trip, options: WireJson.Options), "manual-trip");
        var tripId = (await ReadAsync(created, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        string tripPath = Root + "/trips/" + tripId;
        using var plannedResponse = await SendAsync(client, HttpMethod.Post, tripPath + "/plan",
            driver.AccessToken, key: "manual-plan", version: "\"1\"");
        var planned = await ReadAsync(plannedResponse, HttpStatusCode.OK);
        string calculate = tripPath + "/manual-recommendations/" + cargoId;
        using var denied = await SendAsync(client, HttpMethod.Post, calculate, outsider.AccessToken, key: "manual");
        await ReadAsync(denied, HttpStatusCode.NotFound);

        using var response = await SendAsync(client, HttpMethod.Post, calculate, driver.AccessToken, key: "manual");
        var recommendation = (await ReadAsync(response, HttpStatusCode.OK)).GetProperty("id").GetGuid();
        int calculated = Volatile.Read(ref calls);
        Assert.True(calculated > 0);
        var redis = services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        string creditsKey = $"waycargo:routing:geoapify:{cacheScope}:budget";
        long reserved = (long)await redis.HashGetAsync(creditsKey, "credits");
        var detailPath = Root + "/manual-recommendations/" + recommendation;
        using var detail = await SendAsync(client, HttpMethod.Get, detailPath, driver.AccessToken);
        Assert.True(detail.Headers.CacheControl is { Private: true, NoStore: true });
        var estimate = await ReadAsync(detail, HttpStatusCode.OK);
        Assert.Equal("Manual", estimate.GetProperty("source").GetString());
        var time = estimate.GetProperty("time").GetProperty("change").Deserialize<TripTime>(WireJson.Options)!;
        Assert.Equal(estimate.GetProperty("totalSeconds").Deserialize<long>(WireJson.Options), time.TotalSeconds);
        Assert.Equal(240, time.ServiceSeconds);
        var timedPickup = estimate.GetProperty("stops").EnumerateArray().Single(stop => stop.GetProperty("kind").GetString() == "Pickup");
        Assert.Equal("120", timedPickup.GetProperty("timing").GetProperty("serviceSeconds").GetString());
        Assert.Equal(calculated, Volatile.Read(ref calls));
        using var hidden = await SendAsync(client, HttpMethod.Get, detailPath, outsider.AccessToken);
        await ReadAsync(hidden, HttpStatusCode.NotFound);

        var application = await SubmitRecommendationAsync(client, driver, recommendation, "manual");
        Assert.Equal(0L, await CountOrdersAsync(db, cargoId));
        using var before = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        Assert.Equal(planned.GetRawText(), (await ReadAsync(before, HttpStatusCode.OK)).GetRawText());
        var applicationPath = Root + "/transport-applications/" + application;
        using var approval = await SendAsync(client, HttpMethod.Post, applicationPath + "/approve",
            shipper.AccessToken, key: "manual-approve", version: "\"1\"");
        var order = await ReadAsync(approval, HttpStatusCode.Created);
        Assert.Equal(calculated, Volatile.Read(ref calls));
        Assert.Equal(reserved, (long)await redis.HashGetAsync(creditsKey, "credits"));
        Assert.Equal(tripId, order.GetProperty("tripId").GetGuid());
        Assert.Equal(1L, await CountOrdersAsync(db, cargoId));
        using var after = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        var updated = await ReadAsync(after, HttpStatusCode.OK);
        Assert.Equal("3", updated.GetProperty("version").GetString());
        var assignedStops = updated.GetProperty("plan").GetProperty("stops").EnumerateArray()
            .Select(x => x.GetProperty("stop"))
            .Where(x => x.GetProperty("cargoId").ValueKind == JsonValueKind.String &&
                x.GetProperty("cargoId").GetGuid() == cargoId);
        Assert.Equal(["Pickup", "Delivery"], assignedStops.Select(x => x.GetProperty("kind").GetString()));
        using var assigned = await SendAsync(client, HttpMethod.Get, Root + "/cargo/" + cargoId, shipper.AccessToken);
        Assert.Equal("Assigned", (await ReadAsync(assigned, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var stale = await SendAsync(client, HttpMethod.Get, detailPath, driver.AccessToken);
        Assert.Equal("StaleVersion", (await ReadAsync(stale, HttpStatusCode.Conflict)).GetProperty("code").GetString());
    }

    [ApiCompositionFact]
    public async Task PrimaryCargoPersistsVerifiedGeometryWithoutCreatingTripsOrOrders()
    {
        int calls = 0;
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate, onGeoapifyCall: () => Interlocked.Increment(ref calls));
        using var client = CreateClient(app, certificate);
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var outsider = await RegisterAsync(client, mail, BusinessRole.Driver);
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NpgsqlDataSource>();
        var admin = await SignInAdministratorAsync(client, services);
        using var vehicle = await SendAsync(client, HttpMethod.Post, Vehicles, driver.AccessToken, Json(Spec), "primary-vehicle");
        var vehicleId = (await ReadAsync(vehicle, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var (cargo, trip) = SyntheticInput(vehicleId);
        var cargoId = await PublishCargoAsync(client, shipper, cargo);
        var departure = trip.Departure.AddMinutes(10);
        PrimaryCargoRequest request = new(cargoId, vehicleId, trip.Stops[0].Visit.Place, departure, trip.LatestEnd, [],
            new(10, 50, 5, 60, 0));
        var path = Root + "/primary-cargo-calculations";
        await Fails(request, driver, "primary", HttpStatusCode.Forbidden, "Forbidden");
        await ApproveDocumentAsync(client, driver, admin, "DriverLicense", driver.Profile.Id);
        await Fails(request, driver, "primary", HttpStatusCode.Forbidden, "Forbidden");
        await ApproveDocumentAsync(client, driver, admin, "VehicleDocument", vehicleId);
        await Fails(request, outsider, "primary", HttpStatusCode.NotFound, "NotFound");
        await Fails(request, shipper, "primary", HttpStatusCode.Forbidden, "Forbidden");

        using var created = await Calculate(request, driver, "primary");
        var receipt = await ReadAsync(created, HttpStatusCode.OK);
        var id = receipt.GetProperty("id").GetGuid();
        var detailPath = path + "/" + id;
        int calculated = Volatile.Read(ref calls);
        using var replayed = await Calculate(request, driver, "primary");
        Assert.Equal(id, (await ReadAsync(replayed, HttpStatusCode.OK)).GetProperty("id").GetGuid());
        await Fails(request with { Costs = null }, driver, "primary", HttpStatusCode.Conflict, "StateConflict");
        using var detail = await SendAsync(client, HttpMethod.Get, detailPath, driver.AccessToken);
        var json = await ReadAsync(detail, HttpStatusCode.OK);
        Assert.False(json.TryGetProperty("jobId", out _));
        Assert.False(json.GetProperty("inputs").TryGetProperty("tripVersion", out _));
        Assert.False(json.GetProperty("terms").TryGetProperty("tripId", out _));
        var result = json.Deserialize<PrimaryCargoCalculation>(WireJson.Options)!;
        Assert.Equal([StopKind.Start, StopKind.Pickup, StopKind.Delivery, StopKind.End],
            result.ProposedRoute.Stops.Select(stop => stop.Stop.Kind));
        Assert.Equal(new Leg(5000, 600), result.ProposedRoute.Route.Legs[0]);
        Assert.Equal(new Leg(0, 0), result.ProposedRoute.Route.Legs[^1]);
        Assert.Equal(result.ProposedRoute.Stops[2].Departure, result.ProposedRoute.Stops[^1].Departure);
        Assert.Equal(120m, result.Economics.KnownCosts.Amount);
        Assert.Equal(17880m, result.Economics.Profit?.Amount);
        Assert.Equal(new TripTime(1200, 1680, 240, 0), result.ProposedRoute.Metrics!.Time);
        Assert.Equal(result.TotalSeconds, result.ProposedRoute.Metrics.Time.TotalSeconds);
        Assert.Equal(50m, result.Economics.Details!.Fuel);
        Assert.Equal(50m, result.Economics.Details.Operating);
        Assert.Equal(20m, result.Economics.Details.Driving);
        Assert.Equal(0m, result.Economics.Details.ServiceWait);
        Assert.Equal(0m, result.Economics.Details.Toll);
        Assert.Equal(2, result.Packing.Steps.Length);
        var stored = await services.GetRequiredService<IPrimaryCargoCalculationReader>().GetCurrentAsync(driver.Profile.Id, id, default);
        Assert.Equal(json.GetRawText(), JsonSerializer.Serialize(stored, WireJson.Options));
        Assert.Equal(calculated, Volatile.Read(ref calls));
        using var hidden = await SendAsync(client, HttpMethod.Get, detailPath, outsider.AccessToken);
        await ReadAsync(hidden, HttpStatusCode.NotFound);

        var historical = result with
        {
            ProposedRoute = result.ProposedRoute with
            {
                Metrics = null,
                Stops = [.. result.ProposedRoute.Stops.Select(stop => stop with { Timing = null })]
            },
            Economics = result.Economics with { Details = null }
        };
        await using (var replace = db.CreateCommand("UPDATE matching.primary_cargo_calculations SET snapshot=$1::jsonb WHERE id=$2"))
        {
            replace.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(historical, WireJson.Options) });
            replace.Parameters.Add(new NpgsqlParameter { Value = id });
            Assert.Equal(1, await replace.ExecuteNonQueryAsync());
        }
        using var historicalResponse = await SendAsync(client, HttpMethod.Get, detailPath, driver.AccessToken);
        var old = (await ReadAsync(historicalResponse, HttpStatusCode.OK)).Deserialize<PrimaryCargoCalculation>(WireJson.Options)!;
        Assert.Null(old.ProposedRoute.Metrics);
        Assert.All(old.ProposedRoute.Stops, stop => Assert.Null(stop.Timing));
        Assert.Null(old.Economics.Details);
        Assert.Equal(result.TotalSeconds, old.TotalSeconds);
        Assert.Equal(result.PlanHash, WireJson.Sha256(new PrimaryCargoPlanHashInput("PrimaryCargoPlan.v1",
            old.Inputs, old.ProposedRoute, old.Packing)));
        Assert.Equal(calculated, Volatile.Read(ref calls));

        await using var racingScope = app.Services.CreateAsyncScope();
        var store = services.GetRequiredService<IPrimaryCargoStore>();
        var rival = racingScope.ServiceProvider.GetRequiredService<IPrimaryCargoStore>();
        var first = result with { Id = Guid.CreateVersion7() };
        var second = result with { Id = Guid.CreateVersion7() };
        var saved = await Task.WhenAll(store.TrySaveAsync(driver.Profile.Id, "race", new("first", first), default),
            rival.TrySaveAsync(driver.Profile.Id, "race", new("second", second), default));
        Assert.Single(saved, won => won);
        var winner = await rival.GetByKeyAsync(driver.Profile.Id, "race", default);
        Assert.Equal(saved[0] ? first.Id : second.Id, winner?.Calculation.Id);

        await using var tripCount = db.CreateCommand("SELECT count(*) FROM trips.trips WHERE driver_id=$1");
        tripCount.Parameters.Add(new NpgsqlParameter { Value = driver.Profile.Id });
        Assert.Equal(0L, (long)(await tripCount.ExecuteScalarAsync())!);
        Assert.Equal(0L, await CountOrdersAsync(db, cargoId));
        using var published = await SendAsync(client, HttpMethod.Get, Root + "/cargo/" + cargoId, shipper.AccessToken);
        Assert.Equal("Published", (await ReadAsync(published, HttpStatusCode.OK)).GetProperty("state").GetString());

        var samePoint = request with { Origin = cargo.Pickup.Place, Costs = null };
        using var samePointCreated = await Calculate(samePoint, driver, "same-point");
        var samePointId = (await ReadAsync(samePointCreated, HttpStatusCode.OK)).GetProperty("id").GetGuid();
        var samePointResult = await services.GetRequiredService<IPrimaryCargoCalculationReader>()
            .GetCurrentAsync(driver.Profile.Id, samePointId, default);
        Assert.Equal(new Leg(0, 0), samePointResult.ProposedRoute.Route.Legs[0]);
        Assert.Equal(new Leg(0, 0), samePointResult.ProposedRoute.Route.Legs[^1]);
        Assert.Null(samePointResult.Economics.Profit);
        Assert.Equal(18000m, samePointResult.Economics.AfterKnownCosts.Amount);

        using var tripResponse = await SendAsync(client, HttpMethod.Post, Root + "/trips", driver.AccessToken,
            JsonContent.Create(trip, options: WireJson.Options), "primary-trip");
        var tripId = (await ReadAsync(tripResponse, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using var planned = await SendAsync(client, HttpMethod.Post, $"{Root}/trips/{tripId}/plan", driver.AccessToken,
            key: "primary-plan", version: "\"1\"");
        await ReadAsync(planned, HttpStatusCode.OK);
        using var busy = await SendAsync(client, HttpMethod.Get, detailPath, driver.AccessToken);
        Assert.Equal("VehicleBusy", (await ReadAsync(busy, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        using var active = await SendAsync(client, HttpMethod.Post, $"{Root}/trips/{tripId}/activate", driver.AccessToken,
            key: "primary-activate", version: "\"2\"");
        Assert.Equal("Active", (await ReadAsync(active, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var otherVehicle = await SendAsync(client, HttpMethod.Post, Vehicles, driver.AccessToken, Json(Spec), "primary-other-vehicle");
        var otherVehicleId = (await ReadAsync(otherVehicle, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApproveDocumentAsync(client, driver, admin, "VehicleDocument", otherVehicleId);
        await Fails(request with { VehicleId = otherVehicleId }, driver, "other-vehicle", HttpStatusCode.Conflict, "DriverBusy");
        var availability = services.GetRequiredService<ITripAvailabilityReader>();
        Assert.Equal(new TripAvailability(false, false),
            await availability.GetAsync(driver.Profile.Id, vehicleId, new(trip.LatestEnd, trip.LatestEnd.AddHours(1)), default));

        Task<HttpResponseMessage> Calculate(PrimaryCargoRequest input, SessionResponse actor, string key) =>
            SendAsync(client, HttpMethod.Post, path, actor.AccessToken, JsonContent.Create(input, options: WireJson.Options), key);

        async Task Fails(PrimaryCargoRequest input, SessionResponse actor, string key, HttpStatusCode status, string code)
        {
            using var failed = await Calculate(input, actor, key);
            Assert.Equal(code, (await ReadAsync(failed, status)).GetProperty("code").GetString());
        }
    }

    [ApiCompositionFact]
    public async Task FlexiblePrimaryTripAcceptsAnExplicitFinishChangeAndKeepsItAfterCancellations()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate);
        using var client = CreateClient(app, certificate);
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var secondShipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        using var vehicle = await SendAsync(client, HttpMethod.Post, Vehicles, driver.AccessToken, Json(Spec), "flex-vehicle");
        var vehicleId = (await ReadAsync(vehicle, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApproveDocumentAsync(client, driver, admin, "DriverLicense", driver.Profile.Id);
        await ApproveDocumentAsync(client, driver, admin, "VehicleDocument", vehicleId);
        var (main, input) = SyntheticInput(vehicleId);
        var mainCargo = await PublishCargoAsync(client, shipper, main);
        var settings = new TripSearchSettings(FrozenHorizonSeconds: 0);
        var primaryRequest = new PrimaryCargoRequest(mainCargo, vehicleId, input.Stops[0].Visit.Place,
            input.Departure.AddMinutes(20), input.LatestEnd, [], new(10, 50, 5, 60, 0), settings);
        using var calculation = await SendAsync(client, HttpMethod.Post, Root + "/primary-cargo-calculations",
            driver.AccessToken, Body(primaryRequest), "flex-primary-calc");
        var primaryCalculationId = (await ReadAsync(calculation, HttpStatusCode.OK)).GetProperty("id").GetGuid();
        var primaryOffer = await Submit(new { PrimaryCalculationId = primaryCalculationId }, "flex-primary", HttpStatusCode.Created);
        using var mainApproval = await Approve(primaryOffer.GetProperty("id").GetGuid(), shipper, "flex-primary-approve");
        var mainOrder = await ReadAsync(mainApproval, HttpStatusCode.Created);
        var tripId = mainOrder.GetProperty("tripId").GetGuid();
        var tripPath = Root + "/trips/" + tripId;
        var initial = await ReadTrip();
        Assert.Equal(TripFinishMode.Flexible, initial.Input.FinishMode);
        var finish = main.Delivery.Place with { Location = new(54, 101.18), DisplayAddress = "Synthetic new finish" };
        var extra = main with
        {
            Pickup = main.Pickup with { Window = new(input.Departure.AddHours(2), input.Departure.AddHours(3)) },
            Delivery = main.Delivery with { Place = finish, Window = new(input.Departure.AddHours(3), input.LatestEnd) }
        };
        // The extra cargo must be picked up while its publication window is still valid.
        var extraCargo = await PublishCargoAsync(client, secondShipper, extra);
        var firstRecommendation = await Recommend(extraCargo, "flex-recommendation-before-edit");
        using var edit = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            Body(initial.Input with { MaxFinishDistanceKm = 30 }), version: "\"1\"");
        await ReadAsync(edit, HttpStatusCode.OK);
        await Submit(new { RecommendationId = firstRecommendation, AcceptFinishChange = true }, "flex-stale", HttpStatusCode.Conflict);
        var recommendation = await Recommend(extraCargo, "flex-recommendation");
        using var details = await SendAsync(client, HttpMethod.Get, Root + "/manual-recommendations/" + recommendation, driver.AccessToken);
        var change = (await ReadAsync(details, HttpStatusCode.OK)).GetProperty("finishChange").Deserialize<FinishChange>(WireJson.Options);
        Assert.Equal(new FinishChange(main.Delivery.Place, finish), change);
        await Submit(new { RecommendationId = recommendation }, "flex-missing-consent", HttpStatusCode.UnprocessableEntity);
        var extraOffer = await Submit(new { RecommendationId = recommendation, AcceptFinishChange = true }, "flex-submit", HttpStatusCode.Created);
        Assert.Equal(main.Delivery.Place, (await ReadTrip()).Plan!.Stops[^1].Stop.Visit.Place);
        var offerId = extraOffer.GetProperty("id").GetGuid();
        using var unauthorized = await Approve(offerId, shipper, "flex-foreign");
        await ReadAsync(unauthorized, HttpStatusCode.NotFound);
        var approvals = await Task.WhenAll(Approve(offerId, secondShipper, "flex-race-1"), Approve(offerId, secondShipper, "flex-race-2"));
        using var accepted = Assert.Single(approvals, reply => reply.StatusCode == HttpStatusCode.Created);
        using var rejected = Assert.Single(approvals, reply => reply.StatusCode != HttpStatusCode.Created);
        Assert.Contains(rejected.StatusCode, new[] { HttpStatusCode.Conflict, HttpStatusCode.PreconditionFailed });
        var order = await ReadAsync(accepted, HttpStatusCode.Created);
        Assert.Equal(1L, await CountOrdersAsync(db, extraCargo));
        var updated = await ReadTrip();
        Assert.Equal(main.Delivery.Place, updated.Input.Stops[^1].Visit.Place);
        Assert.Equal(finish, updated.Plan!.Stops[^1].Stop.Visit.Place);
        Assert.Equal(initial.Plan!.Stops.Where(s => s.Stop.OrderId.HasValue).Select(s => s.Stop),
            updated.Plan.Stops.Where(s => s.Stop.CargoId == mainCargo).Select(s => s.Stop));
        Assert.True(await ScalarAsync<bool>(db, """
            SELECT EXISTS (SELECT 1 FROM trips.route_plans WHERE trip_id=$1 AND version=2 AND ST_SRID(geometry)=4326)
            """, tripId, default));
        Assert.True(await ScalarAsync<bool>(db, """
            SELECT EXISTS (SELECT 1 FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='order.confirmed.v1')
            """, order.GetProperty("id").GetGuid(), default));

        await Cancel(mainOrder.GetProperty("id").GetGuid(), shipper, "flex-cancel-primary");
        var remaining = await ReadTrip();
        Assert.Equal(mainOrder.GetProperty("id").GetGuid(), remaining.PrimaryOrderId);
        Assert.DoesNotContain(remaining.Plan!.Stops, s => s.Stop.Kind == StopKind.Waypoint);
        Assert.Equal(extraCargo, Assert.Single(remaining.Commitments).Cargo.Id);
        Assert.Equal(finish, remaining.Plan!.Stops[^1].Stop.Visit.Place);
        await Cancel(order.GetProperty("id").GetGuid(), secondShipper, "flex-cancel-extra");
        var empty = await ReadTrip();
        Assert.Empty(empty.Commitments);
        Assert.Equal(finish, empty.Plan!.Stops[^1].Stop.Visit.Place);
        Assert.Equal(main.Delivery.Place, empty.Input.Stops[^1].Visit.Place);
        using var list = await SendAsync(client, HttpMethod.Get, Root + "/trips/mine", driver.AccessToken);
        var listed = Assert.Single((await ReadAsync(list, HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
        Assert.Equal(finish.DisplayAddress, listed.GetProperty("destination").GetString());

        async Task<Trip> ReadTrip()
        {
            using var response = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
            return (await ReadAsync(response, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        }

        async Task<Guid> Recommend(Guid cargoId, string key)
        {
            using var response = await SendAsync(client, HttpMethod.Post, tripPath + "/manual-recommendations/" + cargoId,
                driver.AccessToken, key: key);
            return (await ReadAsync(response, HttpStatusCode.OK)).GetProperty("id").GetGuid();
        }

        async Task<JsonElement> Submit<T>(T body, string key, HttpStatusCode status)
        {
            using var response = await SendAsync(client, HttpMethod.Post, Root + "/transport-applications",
                driver.AccessToken, Body(body), key);
            return await ReadAsync(response, status);
        }

        Task<HttpResponseMessage> Approve(Guid id, SessionResponse actor, string key) =>
            SendAsync(client, HttpMethod.Post, Root + $"/transport-applications/{id}/approve",
                actor.AccessToken, key: key, version: "\"1\"");

        async Task Cancel(Guid id, SessionResponse actor, string key)
        {
            using var response = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{id}/cancel",
                actor.AccessToken, Json("""{"reason":"Synthetic cancellation"}"""), key, "\"1\"");
            await ReadAsync(response, HttpStatusCode.OK);
        }

        static JsonContent Body<T>(T body) => JsonContent.Create(body, options: WireJson.Options);
    }

    [ApiCompositionFact]
    public async Task IndependentFlexibleTripRejectsLegacyOffersAndKeepsTheOriginalVisitThroughPlanChanges()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate);
        using var client = CreateClient(app, certificate);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        var (cargo, trip) = SyntheticInput(Guid.Empty);
        var original = trip.Stops[^1].Visit with
        {
            Window = new(trip.Departure, trip.Departure.AddMinutes(95)), ServiceSeconds = 120
        };
        trip = trip with { FinishMode = TripFinishMode.Flexible,
            Stops = trip.Stops.SetItem(1, trip.Stops[1] with { Visit = original }) };
        cargo = cargo with { Delivery = cargo.Delivery with { Window = new(trip.Departure.AddHours(2), trip.LatestEnd) } };
        var tripId = await PrepareCompetingTripAsync(client, driver, admin, trip);
        var cargoId = await PublishCargoAsync(client, shipper, cargo);
        var tripPath = Root + "/trips/" + tripId;
        var legacyRec = await Recommend("independent-legacy-rec");
        var legacyOffer = await Submit(legacyRec, "independent-legacy-offer", HttpStatusCode.Created);
        var legacyId = legacyOffer.GetProperty("id").GetGuid();
        // Model the pre-R05.1.4 shape of a proposal and a Pending application.
        await RemoveWaypointAsync("""
            UPDATE matching.recommendations SET snapshot = jsonb_set(snapshot, '{proposedRoute,stops}',
              (SELECT jsonb_agg(stop) FROM jsonb_array_elements(snapshot#>'{proposedRoute,stops}') stop
               WHERE stop#>>'{stop,id}' <> $2::text)) WHERE id=$1
            """, legacyRec);
        await RemoveWaypointAsync("""
            UPDATE orders.transport_applications SET submitted = jsonb_set(submitted, '{proposedRoute,stops}',
              (SELECT jsonb_agg(stop) FROM jsonb_array_elements(submitted#>'{proposedRoute,stops}') stop
               WHERE stop#>>'{stop,id}' <> $2::text)) WHERE id=$1
            """, legacyId);
        using var oldDetails = await SendAsync(client, HttpMethod.Get, Root + "/manual-recommendations/" + legacyRec, driver.AccessToken);
        Assert.Equal(ErrorCodes.StaleVersion, (await ReadAsync(oldDetails, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        using var oldApproval = await Approve(legacyId, "independent-old-approval");
        Assert.Equal(ErrorCodes.TermsChanged, (await ReadAsync(oldApproval, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        await Submit(legacyRec, "independent-old-resubmit", HttpStatusCode.Conflict);
        Assert.Equal(0L, await CountOrdersAsync(db, cargoId));

        var recommendation = await Recommend("independent-new-rec");
        var offer = await Submit(recommendation, "independent-new-offer", HttpStatusCode.Created);
        var id = offer.GetProperty("id").GetGuid();
        var race = await Task.WhenAll(Approve(id, "independent-race-1"), Approve(id, "independent-race-2"));
        using var success = Assert.Single(race, reply => reply.StatusCode == HttpStatusCode.Created);
        using var conflict = Assert.Single(race, reply => reply != success);
        Assert.Contains(conflict.StatusCode, new[] { HttpStatusCode.Conflict, HttpStatusCode.PreconditionFailed });
        var order = await ReadAsync(success, HttpStatusCode.Created);
        Assert.Equal(1L, await CountOrdersAsync(db, cargoId));
        var current = await ReadTrip();
        VerifyVisit(current);
        var end = current.Input.Stops[^1];
        using var rejectedEdit = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            Body(current.Input with { Stops = current.Input.Stops.SetItem(1, end with
                { Visit = original with { ServiceSeconds = 0 } }) }), version: $"\"{current.Version}\"");
        await ReadAsync(rejectedEdit, HttpStatusCode.Conflict);
        using var validEdit = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            Body(current.Input with { LatestEnd = current.Input.LatestEnd.AddMinutes(10) }), version: $"\"{current.Version}\"");
        await ReadAsync(validEdit, HttpStatusCode.OK);
        current = await ReadTrip();
        VerifyVisit(current);
        using var activated = await SendAsync(client, HttpMethod.Post, tripPath + "/activate", driver.AccessToken,
            key: "independent-activate", version: $"\"{current.Version}\"");
        await ReadAsync(activated, HttpStatusCode.OK);
        current = await ReadTrip();
        using var departed = await SendAsync(client, HttpMethod.Post, tripPath + $"/stops/{current.Plan!.Stops[0].Stop.Id}/complete",
            driver.AccessToken, key: "independent-departed", version: $"\"{current.Version}\"");
        await ReadAsync(departed, HttpStatusCode.OK);
        current = await ReadTrip();
        var completedStart = current.Plan!.Stops[0];
        using var replan = await SendAsync(client, HttpMethod.Post, tripPath + "/replan", driver.AccessToken,
            key: "independent-replan", version: $"\"{current.Version}\"");
        await ReadAsync(replan, HttpStatusCode.OK);
        current = await ReadTrip();
        VerifyVisit(current);
        Assert.Equal(completedStart, current.Plan!.Stops[0]);
        using var cancellation = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{order.GetProperty("id").GetGuid()}/cancel",
            shipper.AccessToken, Json("""{"reason":"Synthetic cancellation"}"""), "independent-cancel", "\"1\"");
        await ReadAsync(cancellation, HttpStatusCode.OK);
        current = await ReadTrip();
        Assert.Empty(current.Commitments);
        VerifyVisit(current);
        Assert.Equal(completedStart, current.Plan!.Stops[0]);

        void VerifyVisit(Trip value)
        {
            var waypoint = Assert.Single(value.Plan!.Stops.Where(item => item.Stop.Kind == StopKind.Waypoint));
            Assert.Equal(tripId, waypoint.Stop.Id);
            Assert.Null(waypoint.Stop.OrderId);
            Assert.Equal(original, waypoint.Stop.Visit);
            Assert.Equal(cargo.Delivery.Place, value.Plan.Stops[^1].Stop.Visit.Place);
        }

        async Task<Trip> ReadTrip()
        {
            using var response = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
            return (await ReadAsync(response, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        }

        async Task<Guid> Recommend(string key)
        {
            using var response = await SendAsync(client, HttpMethod.Post, tripPath + "/manual-recommendations/" + cargoId,
                driver.AccessToken, key: key);
            return (await ReadAsync(response, HttpStatusCode.OK)).GetProperty("id").GetGuid();
        }

        async Task<JsonElement> Submit(Guid recommendationId, string key, HttpStatusCode status)
        {
            using var response = await SendAsync(client, HttpMethod.Post, Root + "/transport-applications",
                driver.AccessToken, Body(new { RecommendationId = recommendationId, AcceptFinishChange = true }), key);
            return await ReadAsync(response, status);
        }

        Task<HttpResponseMessage> Approve(Guid id, string key) =>
            SendAsync(client, HttpMethod.Post, Root + $"/transport-applications/{id}/approve",
                shipper.AccessToken, key: key, version: "\"1\"");

        async Task RemoveWaypointAsync(string sql, Guid id)
        {
            await using var command = db.CreateCommand(sql);
            command.Parameters.AddWithValue(id);
            command.Parameters.AddWithValue(tripId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        static JsonContent Body<T>(T body) => JsonContent.Create(body, options: WireJson.Options);
    }

    [ApiCompositionFact]
    public async Task PublishedDetailsUseAuthoritativeCargoAndIdentityWithoutConsultingGeoapify()
    {
        int geoapifyCalls = 0;
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate,
            onGeoapifyCall: () => Interlocked.Increment(ref geoapifyCalls));
        using var client = CreateClient(app, certificate);
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var (cargo, _) = SyntheticInput(Guid.Empty);
        var cargoId = await PublishCargoAsync(client, shipper, cargo);
        var path = Root + $"/cargo/{cargoId}";
        var reviewsPath = path + "/published-details/reviews";
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var cards = scope.ServiceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<CargoCardDocument>(MongoReadModels.CargoCollection);
        // The catalog uses PostgreSQL for the entire page if any projection in it is missing or stale.
        // Other API tests can leave undispatched outbox messages in the shared test database.
        var source = scope.ServiceProvider.GetRequiredService<PostgresCargoCardSource>();
        var pageCards = await source.ListPublishedCardsAsync(null, 101, default);
        foreach (var card in pageCards.Where(card => card.Id != cargoId))
        {
            await cards.ReplaceOneAsync(row => row.Id == card.Id, new CargoCardDocument(card.Id, card.Version,
                new(card.PickupLocality, card.DeliveryLocality, card.PickupEnd.UtcDateTime,
                    card.DeliveryEnd.UtcDateTime, card.ExpiresAt.UtcDateTime,
                    card.MassKg, card.VolumeM3, card.PriceAmount, card.Currency)), new ReplaceOptions { IsUpsert = true });
        }
        var projection = new CargoCardDocument(cargoId, 2, new("Projected pickup", "Projected delivery",
            cargo.Pickup.Window.End.UtcDateTime, cargo.Delivery.Window.End.UtcDateTime,
            cargo.Pickup.Window.End.UtcDateTime, 250m, 1m, cargo.Price.Amount, "RUB"));
        await cards.InsertOneAsync(projection);

        try
        {
            using var summary = await SendAsync(client, HttpMethod.Get, Root + "/cargo/published/summary?limit=100",
                driver.AccessToken);
            var item = Assert.Single((await ReadAsync(summary, HttpStatusCode.OK)).GetProperty("items").EnumerateArray(),
                row => row.GetProperty("id").GetGuid() == cargoId);
            Assert.Equal("Projected pickup", item.GetProperty("pickupLocality").GetString());
            Assert.DoesNotContain("Synthetic pickup", item.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(shipper.Profile.Email, item.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.False(item.TryGetProperty("shipperDisplayName", out _));
            Assert.False(item.TryGetProperty("shipperReputation", out _));

            using var empty = await SendAsync(client, HttpMethod.Get, reviewsPath, driver.AccessToken);
            var emptyPage = await ReadAsync(empty, HttpStatusCode.OK);
            Assert.Equal("0", emptyPage.GetProperty("count").GetString());
            Assert.Equal(JsonValueKind.Null, emptyPage.GetProperty("average").ValueKind);

            Guid first = Guid.CreateVersion7(), second = Guid.CreateVersion7();
            if (first.CompareTo(second) > 0) (first, second) = (second, first);
            var moderatedOrder = await SeedClosedOrderAsync(db, driver.Profile.Id, shipper.Profile.Id);
            await using var seed = db.CreateCommand("""
                INSERT INTO reviews.reviews(id,order_id,author_id,recipient_id,recipient_role,rating,comment,created_at,hidden)
                VALUES ($1,$3,$7,$8,'Shipper',5,'First',statement_timestamp(),false),
                    ($2,$4,$7,$8,'Shipper',3,'Second',statement_timestamp(),false),
                    (gen_random_uuid(),$5,$7,$8,'Shipper',1,'Hidden',statement_timestamp(),true),
                    (gen_random_uuid(),$6,$7,$8,'Driver',2,'Driver only',statement_timestamp(),false)
                """);
            foreach (Guid parameter in new[] { first, second, Guid.NewGuid(), moderatedOrder, Guid.NewGuid(),
                         Guid.NewGuid(), driver.Profile.Id, shipper.Profile.Id })
                seed.Parameters.Add(new NpgsqlParameter { Value = parameter });
            await seed.ExecuteNonQueryAsync();

            using var response = await SendAsync(client, HttpMethod.Get, path + "/published-details", driver.AccessToken);
            var detail = await ReadAsync(response, HttpStatusCode.OK);
            Assert.Equal(cargo.Pickup.Place.DisplayAddress, detail.GetProperty("pickup").GetProperty("displayAddress").GetString());
            Assert.Equal(shipper.Profile.DisplayName, detail.GetProperty("shipperDisplayName").GetString());
            Assert.DoesNotContain(shipper.Profile.Email, detail.GetRawText(), StringComparison.OrdinalIgnoreCase);
            var reputation = detail.GetProperty("shipperReputation");
            Assert.Equal("2", reputation.GetProperty("count").GetString());
            Assert.Equal(4m, reputation.GetProperty("average").Deserialize<decimal>(WireJson.Options));
            Assert.False(detail.TryGetProperty("shipperId", out _));

            using var reviews = await SendAsync(client, HttpMethod.Get, reviewsPath + "?limit=1", driver.AccessToken);
            var page = await ReadAsync(reviews, HttpStatusCode.OK);
            Assert.True(reviews.Headers.CacheControl is { Private: true, NoStore: true });
            var review = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(second, review.GetProperty("id").GetGuid());
            Assert.Equal(new[] { "comment", "createdAt", "id", "rating" },
                review.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            string cursor = page.GetProperty("nextCursor").GetString()!;
            var nextPagePath = reviewsPath + "?limit=1&cursor=" + cursor;
            using var next = await SendAsync(client, HttpMethod.Get, nextPagePath, driver.AccessToken);
            var remaining = await ReadAsync(next, HttpStatusCode.OK);
            Assert.Equal(first, Assert.Single(remaining.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            Assert.Equal(JsonValueKind.Null, remaining.GetProperty("nextCursor").ValueKind);
            using var driverRating = await SendAsync(client, HttpMethod.Get, Root + $"/drivers/{shipper.Profile.Id}/reviews");
            var distinctRating = await ReadAsync(driverRating, HttpStatusCode.OK);
            Assert.Equal(2m, distinctRating.GetProperty("average").Deserialize<decimal>(WireJson.Options));
            using var anonymous = await SendAsync(client, HttpMethod.Get, nextPagePath);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using var owner = await SendAsync(client, HttpMethod.Get, nextPagePath, shipper.AccessToken);
            await ReadAsync(owner, HttpStatusCode.NotFound);
            var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
            using var hide = await SendAsync(client, HttpMethod.Post, Root + $"/admin/reviews/{second}/moderate",
                admin.AccessToken, Json("""{"hidden":true,"reason":"Synthetic moderation"}"""), "hide", "\"1\"");
            await ReadAsync(hide, HttpStatusCode.OK);
            using var updatedDetails = await SendAsync(client, HttpMethod.Get, path + "/published-details", driver.AccessToken);
            using var updatedReviews = await SendAsync(client, HttpMethod.Get, reviewsPath, driver.AccessToken);
            var updatedSummary = (await ReadAsync(updatedDetails, HttpStatusCode.OK)).GetProperty("shipperReputation");
            var updatedPage = await ReadAsync(updatedReviews, HttpStatusCode.OK);
            Assert.Equal(updatedSummary.GetProperty("average").GetString(), updatedPage.GetProperty("average").GetString());
            Assert.Equal("1", updatedSummary.GetProperty("count").GetString());
            Assert.Equal("1", updatedPage.GetProperty("count").GetString());
            Assert.Equal(first, Assert.Single(updatedPage.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            Assert.Equal(0, Volatile.Read(ref geoapifyCalls));

            using var cancelled = await SendAsync(client, HttpMethod.Post, path + "/cancel", shipper.AccessToken,
                key: "cancel-cargo", version: "\"2\"");
            await ReadAsync(cancelled, HttpStatusCode.OK);
            Assert.NotNull((await cards.Find(card => card.Id == cargoId).SingleAsync()).Card);
            using var hidden = await SendAsync(client, HttpMethod.Get, path + "/published-details", driver.AccessToken);
            await ReadAsync(hidden, HttpStatusCode.NotFound);
            using var hiddenReviews = await SendAsync(client, HttpMethod.Get, nextPagePath, driver.AccessToken);
            await ReadAsync(hiddenReviews, HttpStatusCode.NotFound);
            using var staleSummary = await SendAsync(client, HttpMethod.Get, Root + "/cargo/published/summary?limit=100",
                driver.AccessToken);
            Assert.DoesNotContain((await ReadAsync(staleSummary, HttpStatusCode.OK)).GetProperty("items").EnumerateArray(),
                row => row.GetProperty("id").GetGuid() == cargoId);
            Assert.Equal(0, Volatile.Read(ref geoapifyCalls));

            await using var worker = await StartWorkerAsync();
            await EventuallyAsync(ct => ScalarAsync<bool>(db, """
                SELECT count(*) = 2
                FROM platform.outbox o JOIN notifications.notifications n ON n.event_id=o.message_id
                WHERE o.aggregate_id=$1 AND o.routing_key='review.moderated.v1' AND o.published_at IS NOT NULL
                """, second, ct));
        }
        finally
        {
            await cards.DeleteOneAsync(card => card.Id == cargoId);
        }
    }

    private static async Task<Guid> SeedClosedOrderAsync(NpgsqlDataSource db, Guid driver, Guid shipper)
    {
        var confirmed = DateTimeOffset.UtcNow.AddDays(-2);
        var delivered = confirmed.AddHours(4);
        var closed = delivered.AddHours(1);
        var price = new Money(1000m, "RUB");
        var terms = new OfferTerms(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), driver, shipper, price,
            new(confirmed, confirmed.AddHours(1)), new(confirmed.AddHours(3), delivered), "synthetic-terms");
        var submitted = new RecommendationSnapshot(Guid.NewGuid(), Guid.NewGuid(), confirmed.AddMinutes(15),
            new(1, 1, 1, "synthetic-routing", "synthetic-packing"), terms,
            new(2, [], new([], [], new(0, 0), Territory.Unknown, null, null, null, "synthetic-routing", null, []), []),
            new("synthetic-packing", "synthetic-input", []), 0, 0, 0,
            new(new(0m, "RUB"), null, []), "synthetic-plan", []);
        var eligibility = new DocumentEligibility(Guid.NewGuid(), 1, Guid.NewGuid(), 1);
        var order = new OrderRecord(Guid.NewGuid(), 5, Guid.NewGuid(), terms.CargoId, terms.TripId, terms.VehicleId,
            driver, shipper, price, OrderState.Closed, confirmed, closed, delivered, closed, Guid.NewGuid());

        await using var seed = db.CreateCommand("""
            WITH application AS (
                INSERT INTO orders.transport_applications (id,version,cargo_id,trip_id,driver_id,shipper_id,
                    recommendation_id,cargo_version,state,created_at,expires_at,submitted,eligibility,order_id)
                VALUES ($1,2,$2,$3,$4,$5,$6,1,'Approved',$7,$7 + interval '2 hours',$8::jsonb,$9::jsonb,$10)
                RETURNING id)
            INSERT INTO orders.orders (id,application_id,cargo_id,trip_id,driver_id,shipper_id,version,state,confirmed_at,snapshot)
            SELECT $10,id,$2,$3,$4,$5,5,'Closed',$7,$11::jsonb FROM application
            """);
        foreach (object value in new object[] { order.ApplicationId, order.CargoId, order.TripId, driver, shipper,
                     submitted.Id, confirmed, JsonSerializer.Serialize(submitted, WireJson.Options),
                     JsonSerializer.Serialize(eligibility, WireJson.Options), order.Id, JsonSerializer.Serialize(order, WireJson.Options) })
            seed.Parameters.Add(new NpgsqlParameter { Value = value });
        Assert.Equal(1, await seed.ExecuteNonQueryAsync());
        return order.Id;
    }

    [ApiCompositionFact]
    public async Task WorkerInvalidatesOldInputsAndShipperClosesDeliveredOrderManually()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        int geoapifyCalls = 0;
        await using var app = await StartAsync(mail, certificate, onGeoapifyCall: () => Interlocked.Increment(ref geoapifyCalls));
        using var client = CreateClient(app, certificate);
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = services.GetRequiredService<NpgsqlDataSource>();
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var admin = await SignInAdministratorAsync(client, services);
        var (cargo, trip) = SyntheticInput(Guid.Empty);
        Guid cargoId = await PublishCargoAsync(client, shipper, cargo);
        Guid tripId = await PrepareCompetingTripAsync(client, driver, admin, trip);
        string tripPath = Root + $"/trips/{tripId}";
        await using var worker = await StartWorkerAsync();
        await EventuallyAsync(ct => ScalarAsync<bool>(database,
            "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", cargoId, ct));

        var initial = await ComputeRecommendationAsync(client, cargoId, tripId, driver, "old-vehicle");
        var pendingId = await SubmitRecommendationAsync(client, driver, initial.Recommendation, "before-revision");
        using var tripResponse = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        var planned = (await ReadAsync(tripResponse, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        // Model an outstanding lease independently of HTTP replay and cache timing.
        Assert.True(await ScalarAsync<bool>(database, """
            UPDATE matching.jobs SET state='Running', lease=gen_random_uuid(),
                lease_until=clock_timestamp()+interval '5 minutes'
            WHERE id=$1 AND state='Completed' RETURNING true
            """, initial.Job, CancellationToken.None));

        using var revised = await SendAsync(client, HttpMethod.Patch, Vehicles + "/" + planned.VehicleId,
            driver.AccessToken, Json("""{"maxPayloadKg":"950"}"""), version: "\"1\"");
        await ReadAsync(revised, HttpStatusCode.OK);
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT inputs_invalidated AND state='Failed' AND reason='StaleVersion' AND lease IS NULL AND lease_until IS NULL
            FROM matching.jobs WHERE id=$1
            """, initial.Job, ct));
        await AssertHiddenAsync(initial);
        Assert.Equal(1L, await ScalarAsync<long>(database,
            "SELECT count(*) FROM matching.recommendations WHERE id=$1", initial.Recommendation, CancellationToken.None));

        using var replanned = await SendAsync(client, HttpMethod.Post, tripPath + "/replan", driver.AccessToken,
            key: "after-vehicle-revision", version: tripResponse.Headers.ETag!.Tag);
        var afterVehicleChanges = (await ReadAsync(replanned, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        var previous = await ComputeRecommendationAsync(client, cargoId, tripId, driver, "old-trip");
        using var latestPlan = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            JsonContent.Create(afterVehicleChanges.Input with { MaxExtraMeters = 55_000 }, options: WireJson.Options),
            version: replanned.Headers.ETag!.Tag);
        var baseline = (await ReadAsync(latestPlan, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(55_000, baseline.Input.MaxExtraMeters);
        Assert.Equal(WireJson.Sha256(afterVehicleChanges.Plan), WireJson.Sha256(baseline.Plan));
        await EventuallyAsync(ct => ScalarAsync<bool>(database,
            "SELECT inputs_invalidated AND state='Completed' FROM matching.jobs WHERE id=$1", previous.Job, ct));
        await AssertHiddenAsync(previous);

        var current = await ComputeRecommendationAsync(client, cargoId, tripId, driver, "current");
        var publisher = services.GetRequiredService<RabbitMqPublisher>();
        var olderTrip = await PriorEventAsync<TripChanged>(tripId, TripsEventTypes.PlanChanged);
        var vehicleChange = await PriorEventAsync<VehicleRevised>(planned.VehicleId, FleetEventTypes.Revised);
        await publisher.PublishAsync(OutboxMessage.FromEvent(olderTrip), CancellationToken.None);
        await publisher.PublishAsync(OutboxMessage.FromEvent(vehicleChange), CancellationToken.None);
        foreach (var replay in new[] {
            OutboxMessage.FromEvent(olderTrip with { EventId = Guid.NewGuid() }),
            OutboxMessage.FromEvent(vehicleChange with { EventId = Guid.NewGuid() }) })
        {
            await publisher.PublishAsync(replay, CancellationToken.None);
            await EventuallyAsync(ct => ScalarAsync<bool>(database, """
                SELECT EXISTS (SELECT 1 FROM platform.inbox WHERE event_id=$1 AND consumer='matching-inputs-v1')
                """, replay.MessageId, ct));
        }
        string recommendationPath = Root + $"/matching-jobs/{current.Job}/recommendations/{current.Recommendation}";
        int beforeRead = Volatile.Read(ref geoapifyCalls);
        using var visible = await SendAsync(client, HttpMethod.Get, recommendationPath, driver.AccessToken);
        var proposal = (await ReadAsync(visible, HttpStatusCode.OK)).GetProperty("route").GetProperty("coordinates");
        using var reopened = await SendAsync(client, HttpMethod.Get, recommendationPath, driver.AccessToken);
        Assert.Equal(proposal.GetRawText(), (await ReadAsync(reopened, HttpStatusCode.OK))
            .GetProperty("route").GetProperty("coordinates").GetRawText());
        Assert.Equal(beforeRead, Volatile.Read(ref geoapifyCalls));
        Assert.True(visible.Headers.CacheControl is { Private: true, NoStore: true });
        using var forbidden = await SendAsync(client, HttpMethod.Get, recommendationPath, shipper.AccessToken);
        await ReadAsync(forbidden, HttpStatusCode.Forbidden);

        string pendingPath = Root + $"/transport-applications/{pendingId}";
        using var pending = await SendAsync(client, HttpMethod.Get, pendingPath, driver.AccessToken);
        Assert.Equal("Pending", (await ReadAsync(pending, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var withdrawn = await SendAsync(client, HttpMethod.Post, pendingPath + "/withdraw", driver.AccessToken,
            key: "withdraw-after-replan", version: pending.Headers.ETag!.Tag);
        await ReadAsync(withdrawn, HttpStatusCode.OK);
        var application = await SubmitRecommendationAsync(client, driver, current.Recommendation, "current");
        await worker.StopAsync();
        int beforeEdit = Volatile.Read(ref geoapifyCalls);
        using var radius = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            JsonContent.Create(baseline.Input with { SearchRadiusKm = 100 }, options: WireJson.Options),
            version: latestPlan.Headers.ETag!.Tag);
        var afterRadius = (await ReadAsync(radius, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(100, afterRadius.Input.SearchRadiusKm);
        Assert.Equal(beforeEdit, Volatile.Read(ref geoapifyCalls));
        Assert.Equal(WireJson.Sha256(baseline.Plan), WireJson.Sha256(afterRadius.Plan));
        Assert.False(await ScalarAsync<bool>(database,
            "SELECT inputs_invalidated FROM matching.jobs WHERE id=$1", current.Job, CancellationToken.None));
        await AssertHiddenAsync(current);
        var submissions = Root + "/transport-applications";
        using var staleBeforeEvent = await SendAsync(client, HttpMethod.Post, submissions, driver.AccessToken,
            Json(JsonSerializer.Serialize(new { recommendationId = current.Recommendation })), "stale-radius-before-event");
        Assert.Equal("StaleVersion", (await ReadAsync(staleBeforeEvent, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        await using var radiusWorker = await StartWorkerAsync();
        await EventuallyAsync(ct => ScalarAsync<bool>(database,
            "SELECT inputs_invalidated FROM matching.jobs WHERE id=$1", current.Job, ct));
        await AssertHiddenAsync(current);
        using var staleAfterEvent = await SendAsync(client, HttpMethod.Post, submissions, driver.AccessToken,
            Json(JsonSerializer.Serialize(new { recommendationId = current.Recommendation })), "stale-radius-after-event");
        Assert.Equal("StaleVersion", (await ReadAsync(staleAfterEvent, HttpStatusCode.Conflict)).GetProperty("code").GetString());

        var approvalPath = Root + $"/transport-applications/{application}/approve";
        Task<HttpResponseMessage> ApproveAsync() => SendAsync(client, HttpMethod.Post, approvalPath,
            shipper.AccessToken, key: "approve-manual-close", version: "\"1\"");
        var race = await Task.WhenAll(ApproveAsync(),
            SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
                JsonContent.Create(afterRadius.Input with { SearchRadiusKm = 150 }, options: WireJson.Options),
                version: radius.Headers.ETag!.Tag));
        using var firstApproval = race[0];
        using var racingEdit = race[1];
        Assert.Contains(racingEdit.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.PreconditionFailed });
        if (firstApproval.StatusCode == HttpStatusCode.Conflict)
        {
            Assert.Equal(HttpStatusCode.OK, racingEdit.StatusCode);
            Assert.Equal("StaleVersion", (await ReadAsync(firstApproval, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        }
        using var approved = firstApproval.StatusCode == HttpStatusCode.Conflict ? await ApproveAsync() : firstApproval;
        Guid order = (await ReadAsync(approved, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using var committedResponse = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        var committed = (await ReadAsync(committedResponse, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Single(committed.Commitments);
        Assert.Equal(proposal.EnumerateArray().SelectMany(line => line.EnumerateArray())
                .SelectMany(point => point.EnumerateArray()).Select(axis => axis.GetDouble()),
            committed.Plan!.Route.Lines.SelectMany(line => line).SelectMany(point => new[] { point.Longitude, point.Latitude }));
        var newSettings = committed.Input with { SearchRadiusKm = 500, MaxExtraSeconds = 12_000,
            FrozenHorizonSeconds = 900, Costs = new(25, 55, 10, 150, 100) };
        using var committedChange = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            JsonContent.Create(newSettings, options: WireJson.Options), version: committedResponse.Headers.ETag!.Tag);
        var afterCommitted = (await ReadAsync(committedChange, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(TripState.Planned, afterCommitted.State);
        Assert.Equal(WireJson.Sha256(committed with
        {
            Version = committed.Version + 1,
            Input = newSettings
        }), WireJson.Sha256(afterCommitted));
        using var tooShort = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            JsonContent.Create(afterCommitted.Input with { LatestEnd = afterCommitted.Input.Departure.AddSeconds(1) },
                options: WireJson.Options), version: committedChange.Headers.ETag!.Tag);
        await ReadAsync(tooShort, HttpStatusCode.UnprocessableEntity);
        using var sameSchedule = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            JsonContent.Create(afterCommitted.Input with { LatestEnd = afterCommitted.Input.LatestEnd.AddMinutes(1) },
                options: WireJson.Options), version: committedChange.Headers.ETag!.Tag);
        var rescheduled = (await ReadAsync(sameSchedule, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(afterCommitted.Plan!.Version + 1, rescheduled.Plan!.Version);
        Assert.Equal(afterCommitted.Plan.Stops.Where(item => item.Stop.OrderId.HasValue).Select(item => item.Stop),
            rescheduled.Plan.Stops.Where(item => item.Stop.OrderId.HasValue).Select(item => item.Stop));
        Assert.Equal(WireJson.Sha256(afterCommitted.Packing), WireJson.Sha256(rescheduled.Packing));
        var (_, deliveryTag, _) = await ReachDeliveredAsync(client, tripId, order, driver, async (tripTag, expected) =>
        {
            using var refused = await SendAsync(client, HttpMethod.Post, tripPath + "/finish-early", driver.AccessToken,
                key: "blocked-before-delivery", version: tripTag);
            Assert.Equal(expected, (await ReadAsync(refused, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        });
        using var activeResponse = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        var active = (await ReadAsync(activeResponse, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(TripState.Active, active.State);
        var activeInput = active.Input with { MaxExtraMeters = 35_000, FrozenHorizonSeconds = 600 };
        using var activeEdit = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            JsonContent.Create(activeInput, options: WireJson.Options), version: activeResponse.Headers.ETag!.Tag);
        var activeEdited = (await ReadAsync(activeEdit, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(WireJson.Sha256(active with { Version = active.Version + 1, Input = activeInput }),
            WireJson.Sha256(activeEdited));
        using var closed = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{order}/close", shipper.AccessToken,
            key: "shipper-manual-close", version: deliveryTag);
        Assert.Equal("Closed", (await ReadAsync(closed, HttpStatusCode.OK)).GetProperty("state").GetString());
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT EXISTS (SELECT 1 FROM notifications.notifications n JOIN platform.outbox o ON n.event_id=o.message_id
            WHERE o.aggregate_id=$1 AND o.routing_key='order.closed.v1' AND o.published_at IS NOT NULL)
            """, order, ct));
        int beforeEarlyFinish = Volatile.Read(ref geoapifyCalls);
        using var earlyFinish = await SendAsync(client, HttpMethod.Post, tripPath + "/finish-early", driver.AccessToken,
            key: "early-after-close", version: activeEdit.Headers.ETag!.Tag);
        var completed = (await ReadAsync(earlyFinish, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.True(completed.FinishedEarly);
        Assert.Equal(TripState.Completed, completed.State);
        Assert.Equal(WireJson.Sha256(activeEdited.Plan), WireJson.Sha256(completed.Plan));
        Assert.Equal(beforeEarlyFinish, Volatile.Read(ref geoapifyCalls));
        Assert.True(await ScalarAsync<bool>(database, "SELECT state='Closed' FROM orders.orders WHERE id=$1", order, default));

        async Task AssertHiddenAsync((Guid Job, Guid Recommendation) stale)
        {
            var path = Root + $"/matching-jobs/{stale.Job}/recommendations";
            using var page = await SendAsync(client, HttpMethod.Get, path, driver.AccessToken);
            Assert.Empty((await ReadAsync(page, HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
            using var detail = await SendAsync(client, HttpMethod.Get, path + "/" + stale.Recommendation, driver.AccessToken);
            await ReadAsync(detail, HttpStatusCode.NotFound);
        }

        async Task<IntegrationEvent<T>> PriorEventAsync<T>(Guid aggregate, string routingKey)
            where T : IIntegrationEventPayload
        {
            await using var command = database.CreateCommand("""
                SELECT body FROM platform.outbox WHERE aggregate_id=$1 AND routing_key=$2
                ORDER BY aggregate_version LIMIT 1
                """);
            command.Parameters.Add(new NpgsqlParameter { Value = aggregate });
            command.Parameters.Add(new NpgsqlParameter { Value = routingKey });
            return JsonSerializer.Deserialize<IntegrationEvent<T>>((string)(await command.ExecuteScalarAsync())!,
                WireJson.Options)!;
        }
    }

    [ApiCompositionFact]
    public async Task ProductionWorkerRetriesS3CleanupAfterUploadRollbackAndFailedIntentCommit()
    {
        await using var worker = BuildWorker();
        using var client = new HttpClient();
        var storage = worker.Services.GetRequiredService<IDocumentObjectStore>();
        var database = worker.Services.GetRequiredService<NpgsqlDataSource>();
        string objectKey = $"documents/ab013-test-{Guid.NewGuid():N}";
        await using var connection = await database.OpenConnectionAsync();
        await using (var intent = new NpgsqlCommand("""
            INSERT INTO documents.upload_intents(object_key, created_at)
            VALUES ($1, clock_timestamp() - interval '1 hour')
            """, connection))
        {
            intent.Parameters.Add(new NpgsqlParameter { Value = objectKey });
            await intent.ExecuteNonQueryAsync();
        }

        await using (var fault = database.CreateCommand("""
            CREATE FUNCTION documents.ab013_reject_sweep() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'AB013 synthetic commit failure'; END; $$;
            CREATE TRIGGER ab013_reject_sweep BEFORE DELETE ON documents.upload_intents
                FOR EACH ROW WHEN (OLD.object_key LIKE 'documents/ab013-test-%')
                EXECUTE FUNCTION documents.ab013_reject_sweep();
            """))
        {
            await fault.ExecuteNonQueryAsync();
        }

        try
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await using var locked = new NpgsqlCommand(
                "SELECT true FROM documents.upload_intents WHERE object_key=$1 FOR UPDATE", connection, transaction);
            locked.Parameters.Add(new NpgsqlParameter { Value = objectKey });
            Assert.Equal(true, await locked.ExecuteScalarAsync());
            await storage.PutAsync(objectKey, new byte[] { 1, 2 }, "application/pdf", CancellationToken.None);
            var url = await storage.CreateDownloadUrlAsync(objectKey, "test.pdf", DateTimeOffset.UtcNow.AddMinutes(2),
                CancellationToken.None);
            await worker.StartAsync();
            await Task.Delay(TimeSpan.FromSeconds(2));
            using var present = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, present.StatusCode);

            // A rolled-back upload leaves its durable intent. The first cleanup deletes the object
            // in S3, then the injected SQL failure rolls back removal of the intent.
            await transaction.RollbackAsync();
            await EventuallyAsync(async ct =>
            {
                using var removed = await client.GetAsync(url, ct);
                return removed.StatusCode == HttpStatusCode.NotFound;
            });
            Assert.True(await IntentExistsAsync(CancellationToken.None));
        }
        finally
        {
            await using var restore = database.CreateCommand("""
                DROP TRIGGER ab013_reject_sweep ON documents.upload_intents;
                DROP FUNCTION documents.ab013_reject_sweep();
                """);
            await restore.ExecuteNonQueryAsync();
        }

        await EventuallyAsync(async ct => !await IntentExistsAsync(ct));
        await worker.StopAsync();

        async Task<bool> IntentExistsAsync(CancellationToken ct)
        {
            await using var pending = database.CreateCommand(
                "SELECT EXISTS (SELECT 1 FROM documents.upload_intents WHERE object_key=$1)");
            pending.Parameters.Add(new NpgsqlParameter { Value = objectKey });
            return await pending.ExecuteScalarAsync(ct) is true;
        }
    }

    private static (CargoForm Cargo, TripInput Trip) SyntheticInput(Guid vehicleId)
    {
        var origin = new Place(new(54, 101), "Synthetic pickup", "Asia/Irkutsk");
        var destination = new Place(new(54, 101.2), "Synthetic delivery", "Asia/Irkutsk");
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddMinutes(-5);
        var end = start.AddHours(5);
        var pickup = origin with { Location = new(54, 101.05) };
        var delivery = destination with { Location = new(54, 101.15) };
        var cargo = new CargoForm("Synthetic cargo", new(pickup, "Example City", new(start, start.AddHours(1)), 120),
            new(delivery, "Example Town", new(start.AddHours(1), end), 120),
            [new(1, "Cuboid", 250m, [Orientation.XYZ], false, true, true, [], [], Size: new(1200, 800, 900))],
            new(18000m, "RUB"));
        var trip = new TripInput(vehicleId, start, end,
            [new(null, StopKind.Start, new(origin, new(start, end), 0)),
             new(null, StopKind.End, new(destination, new(start, end), 0))], [], FrozenHorizonSeconds: 0);
        return (cargo, trip);
    }

    private static async Task<Guid> PublishCargoAsync(HttpClient client, SessionResponse shipper, CargoForm cargo, string suffix = "")
    {
        using var draft = await SendAsync(client, HttpMethod.Post, Root + "/cargo", shipper.AccessToken,
            JsonContent.Create(cargo, options: WireJson.Options), "cargo" + suffix);
        var cargoId = (await ReadAsync(draft, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using var published = await SendAsync(client, HttpMethod.Post, Root + $"/cargo/{cargoId}/publish", shipper.AccessToken,
            Json("{}"), "publish" + suffix, "\"1\"");
        Assert.Equal("Published", (await ReadAsync(published, HttpStatusCode.OK)).GetProperty("state").GetString());
        return cargoId;
    }

    private static async Task<Guid> PrepareCompetingTripAsync(HttpClient client, SessionResponse driver,
        SessionResponse admin, TripInput trip)
    {
        using var vehicle = await SendAsync(client, HttpMethod.Post, Vehicles, driver.AccessToken, Json(Spec), "vehicle");
        var vehicleId = (await ReadAsync(vehicle, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApproveDocumentAsync(client, driver, admin, "DriverLicense", driver.Profile.Id);
        await ApproveDocumentAsync(client, driver, admin, "VehicleDocument", vehicleId);
        using var created = await SendAsync(client, HttpMethod.Post, Root + "/trips", driver.AccessToken,
            JsonContent.Create(trip with { VehicleId = vehicleId }, options: WireJson.Options), "trip");
        var tripId = (await ReadAsync(created, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using var planned = await SendAsync(client, HttpMethod.Post, Root + $"/trips/{tripId}/plan", driver.AccessToken,
            key: "plan", version: "\"1\"");
        await ReadAsync(planned, HttpStatusCode.OK);
        return tripId;
    }

    private static async Task<Guid> CheckApprovalAsync(HttpClient client, IServiceProvider services, WebApplication worker,
        WebApplication restartedWorker, string certificateHash, Guid cargoId, Guid tripId, Guid otherTripId,
        SessionResponse shipper, SessionResponse driver, SessionResponse otherDriver, SessionResponse admin)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        var mongo = services.GetRequiredService<IMongoDatabase>();
        var cards = mongo.GetCollection<CargoCardDocument>(MongoReadModels.CargoCollection);
        await EventuallyAsync(async ct =>
            await cards.Find(card => card.Id == cargoId).FirstOrDefaultAsync(ct) is { Card: not null } &&
            await ScalarAsync<bool>(database, "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", cargoId, ct) &&
            await ScalarAsync<bool>(database, """
                SELECT EXISTS (SELECT 1 FROM platform.outbox o JOIN notifications.notifications n ON n.event_id=o.message_id
                WHERE o.aggregate_id=$1 AND o.routing_key='cargo.published.v1' AND o.published_at IS NOT NULL
                    AND n.type='cargo.published.v1')
                """, cargoId, ct));
        var original = await cards.Find(card => card.Id == cargoId).SingleAsync();
        const string marker = "Synthetic projection marker";
        string catalog = Root + "/cargo/published/summary";
        try
        {
            await cards.ReplaceOneAsync(card => card.Id == cargoId,
                original with { Card = original.Card! with { PickupLocality = marker } });
            Assert.Equal(marker, await CardLocalityAsync());
            await cards.ReplaceOneAsync(card => card.Id == cargoId, original with { Card = null });
            Assert.Equal(original.Card!.PickupLocality, await CardLocalityAsync());
        }
        finally
        {
            await cards.ReplaceOneAsync(card => card.Id == cargoId, original);
        }

        async Task<string?> CardLocalityAsync()
        {
            using var page = await SendAsync(client, HttpMethod.Get, catalog, driver.AccessToken);
            var card = Assert.Single((await ReadAsync(page, HttpStatusCode.OK)).GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == cargoId);
            return card.GetProperty("pickupLocality").GetString();
        }

        var (first, recommendation) = await CreateApplicationAsync(client, cargoId, tripId, driver, "first",
            job => ReplayCommandAsync(services, database, job));
        var (second, _) = await CreateApplicationAsync(client, cargoId, otherTripId, otherDriver, "first");
        var approval = Root + "/transport-applications/";
        var cargoPath = Root + $"/cargo/{cargoId}";
        var firstTrip = Root + $"/trips/{tripId}";
        const string failOutbox = """
            CREATE FUNCTION platform.ab01_test_fail_confirmation() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Injected failure saving the confirmation event';
            END $$;
            CREATE TRIGGER ab01_test_fail_confirmation BEFORE INSERT ON platform.outbox FOR EACH ROW
                WHEN (NEW.routing_key = 'order.confirmed.v1')
                EXECUTE FUNCTION platform.ab01_test_fail_confirmation();
            """;
        const string removeFailure = """
            DROP TRIGGER ab01_test_fail_confirmation ON platform.outbox;
            DROP FUNCTION platform.ab01_test_fail_confirmation();
            """;
        await using (var inject = database.CreateCommand(failOutbox))
            await inject.ExecuteNonQueryAsync();
        try
        {
            using var failed = await SendAsync(client, HttpMethod.Post, approval + first + "/approve", shipper.AccessToken,
                key: "approve", version: "\"1\"");
            Assert.True((int)failed.StatusCode >= 500);
        }
        finally
        {
            await using var remove = database.CreateCommand(removeFailure);
            await remove.ExecuteNonQueryAsync();
        }
        using var unchangedCargo = await SendAsync(client, HttpMethod.Get, cargoPath, shipper.AccessToken);
        Assert.Equal("Published", (await ReadAsync(unchangedCargo, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var unchangedTrip = await SendAsync(client, HttpMethod.Get, firstTrip, driver.AccessToken);
        Assert.Equal("\"2\"", unchangedTrip.Headers.ETag?.Tag);
        using var pending = await SendAsync(client, HttpMethod.Get, approval + first, driver.AccessToken);
        Assert.Equal("Pending", (await ReadAsync(pending, HttpStatusCode.OK)).GetProperty("state").GetString());
        Assert.Equal(0L, await CountOrdersAsync(database, cargoId));

        var firstRequest = SendAsync(client, HttpMethod.Post, approval + first + "/approve", shipper.AccessToken,
            key: "approve", version: "\"1\"");
        var secondRequest = SendAsync(client, HttpMethod.Post, approval + second + "/approve", shipper.AccessToken,
            key: "approve-other", version: "\"1\"");
        await Task.WhenAll(firstRequest, secondRequest);
        using var firstResponse = await firstRequest;
        using var secondResponse = await secondRequest;
        bool firstWon = firstResponse.StatusCode == HttpStatusCode.Created;
        var order = await ReadAsync(firstWon ? firstResponse : secondResponse, HttpStatusCode.Created);
        Assert.Contains((firstWon ? secondResponse : firstResponse).StatusCode,
            new[] { HttpStatusCode.Conflict, HttpStatusCode.PreconditionFailed });
        var orderId = order.GetProperty("id").GetGuid();
        Assert.Equal(1L, await CountOrdersAsync(database, cargoId));
        using var replay = await SendAsync(client, HttpMethod.Post, approval + (firstWon ? first : second) + "/approve",
            shipper.AccessToken, key: firstWon ? "approve" : "approve-other", version: "\"1\"");
        Assert.Equal(orderId, (await ReadAsync(replay, HttpStatusCode.Created)).GetProperty("id").GetGuid());
        using var loser = await SendAsync(client, HttpMethod.Get, approval + (firstWon ? second : first),
            (firstWon ? otherDriver : driver).AccessToken);
        Assert.Equal("Invalidated", (await ReadAsync(loser, HttpStatusCode.OK)).GetProperty("state").GetString());

        var orderPath = Root + $"/orders/{orderId}";
        var carrier = firstWon ? driver : otherDriver;
        var outsider = firstWon ? otherDriver : driver;
        using var assignedDetails = await SendAsync(client, HttpMethod.Get, cargoPath + "/published-details", outsider.AccessToken);
        await ReadAsync(assignedDetails, HttpStatusCode.NotFound);
        using var assignedReviews = await SendAsync(client, HttpMethod.Get, cargoPath + "/published-details/reviews", carrier.AccessToken);
        await ReadAsync(assignedReviews, HttpStatusCode.NotFound);
        using var shipperDetail = await SendAsync(client, HttpMethod.Get, orderPath, shipper.AccessToken);
        Assert.Equal(carrier.Profile.Email, (await ReadAsync(shipperDetail, HttpStatusCode.OK))
            .GetProperty("contact").GetProperty("email").GetString());
        using var carrierDetail = await SendAsync(client, HttpMethod.Get, orderPath, carrier.AccessToken);
        Assert.Equal(shipper.Profile.Email, (await ReadAsync(carrierDetail, HttpStatusCode.OK))
            .GetProperty("contact").GetProperty("email").GetString());
        using var shipperHistory = await SendAsync(client, HttpMethod.Get, orderPath + "/history", shipper.AccessToken);
        Assert.Equal("Confirmed", (await ReadAsync(shipperHistory, HttpStatusCode.OK))
            .GetProperty("items")[0].GetProperty("state").GetString());
        using var driverHistory = await SendAsync(client, HttpMethod.Get, orderPath + "/history",
            (firstWon ? driver : otherDriver).AccessToken);
        await ReadAsync(driverHistory, HttpStatusCode.OK);
        using var outsiderHistory = await SendAsync(client, HttpMethod.Get, orderPath + "/history",
            (firstWon ? otherDriver : driver).AccessToken);
        await ReadAsync(outsiderHistory, HttpStatusCode.NotFound);
        using var cancelled = await SendAsync(client, HttpMethod.Post, orderPath + "/cancel", shipper.AccessToken,
            Json("""{"reason":"Synthetic cancellation"}"""), "cancel", "\"1\"");
        Assert.Equal("Cancelled", (await ReadAsync(cancelled, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var released = await SendAsync(client, HttpMethod.Get, cargoPath, shipper.AccessToken);
        Assert.Equal("Published", (await ReadAsync(released, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var stale = await SendAsync(client, HttpMethod.Post, Root + "/transport-applications", driver.AccessToken,
            JsonContent.Create(new { recommendationId = recommendation }), "stale-submission");
        await ReadAsync(stale, HttpStatusCode.Conflict);

        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT EXISTS (SELECT 1 FROM matching.cargo_candidates c JOIN platform.outbox o ON o.aggregate_id=c.cargo_id
            WHERE c.cargo_id=$1 AND o.routing_key='cargo.republished.v1' AND c.published AND c.version=o.aggregate_version)
            """, cargoId, ct));
        await worker.StopAsync();
        var (expiring, _) = await CreateApplicationAsync(client, cargoId, tripId, driver, "expiring", async job =>
        {
            // Simulate a process that consumed the first command and died before clearing its lease.
            Assert.True(await ScalarAsync<bool>(database, """
                WITH dispatched AS (
                    UPDATE platform.outbox SET published_at=clock_timestamp()
                    WHERE aggregate_id=$1 AND routing_key='matching.compute.v1' RETURNING 1
                )
                UPDATE matching.jobs SET state='Running', lease=id, lease_until=clock_timestamp()-interval '1 second'
                WHERE id=$1 AND state='Queued' AND EXISTS (SELECT 1 FROM dispatched) RETURNING true
                """, job, CancellationToken.None));
            await restartedWorker.StartAsync();
        });
        Assert.True(await ScalarAsync<bool>(database, """
            UPDATE orders.transport_applications SET created_at=created_at-interval '2 hours',
                expires_at=clock_timestamp()-interval '1 second'
            WHERE id=$1 AND state='Pending' RETURNING true
            """, expiring, CancellationToken.None));
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT EXISTS (SELECT 1 FROM orders.transport_applications WHERE id=$1 AND state='Expired')
            """, expiring, ct));
        var (next, _) = await CreateApplicationAsync(client, cargoId, tripId, driver, "next");
        using var approved = await SendAsync(client, HttpMethod.Post, approval + next + "/approve", shipper.AccessToken,
            key: "confirm-delivery-order", version: "\"1\"");
        Guid deliveryOrderId = (await ReadAsync(approved, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await DeliverAsync(client, database, certificateHash, tripId, deliveryOrderId, driver, shipper, admin);
        await CheckReviewAndNotificationsAsync(client, deliveryOrderId, driver, shipper, admin);
        using var completedCargo = await SendAsync(client, HttpMethod.Get, cargoPath, shipper.AccessToken);
        Assert.Equal("Completed", (await ReadAsync(completedCargo, HttpStatusCode.OK)).GetProperty("state").GetString());
        var history = mongo.GetCollection<OrderHistoryDocument>(MongoReadModels.HistoryCollection);
        await EventuallyAsync(async ct =>
            await cards.Find(card => card.Id == cargoId).FirstOrDefaultAsync(ct) is { Card: null } &&
            await history.CountDocumentsAsync(row => row.OrderId == deliveryOrderId && row.State == OrderState.Closed,
                cancellationToken: ct) == 1);
        var timeline = Root + $"/orders/{deliveryOrderId}/timeline";
        using var outsiderTimeline = await SendAsync(client, HttpMethod.Get, timeline, otherDriver.AccessToken);
        await ReadAsync(outsiderTimeline, HttpStatusCode.NotFound);
        var firstTransition = await history.Find(row => row.OrderId == deliveryOrderId && row.Version == 1).SingleAsync();
        var secondTransition = await history.Find(row => row.OrderId == deliveryOrderId && row.Version == 2).SingleAsync();
        var timeMarker = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await history.ReplaceOneAsync(row => row.Id == firstTransition.Id, firstTransition with { OccurredAtUtc = timeMarker });
        try
        {
            using var mongoPage = await SendAsync(client, HttpMethod.Get, timeline + "?limit=1", shipper.AccessToken);
            var firstPage = await ReadAsync(mongoPage, HttpStatusCode.OK);
            var firstItem = Assert.Single(firstPage.GetProperty("items").EnumerateArray());
            Assert.Equal(timeMarker, firstItem.GetProperty("occurredAt").GetDateTime());
            string cursor = firstPage.GetProperty("nextCursor").GetString()!;
            await history.DeleteOneAsync(row => row.Id == secondTransition.Id);
            using var fallbackPage = await SendAsync(client, HttpMethod.Get,
                timeline + "?limit=1&cursor=" + cursor, driver.AccessToken);
            var nextItem = Assert.Single((await ReadAsync(fallbackPage, HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
            Assert.Equal("2", nextItem.GetProperty("version").GetString());
            Assert.Equal("Loaded", nextItem.GetProperty("state").GetString());
        }
        finally
        {
            var upsert = new ReplaceOptions { IsUpsert = true };
            await history.ReplaceOneAsync(row => row.Id == firstTransition.Id, firstTransition, upsert);
            await history.ReplaceOneAsync(row => row.Id == secondTransition.Id, secondTransition, upsert);
        }
        await ReplayStaleCargoEventAsync(services, database, cargoId, cards);
        return deliveryOrderId;
    }

    private static async Task CheckMaintenanceAsync(HttpClient client, IServiceProvider services, CargoForm cargo,
        SessionResponse shipper, SessionResponse driver, Guid tripId)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        using var draft = await SendAsync(client, HttpMethod.Post, Root + "/cargo", shipper.AccessToken,
            JsonContent.Create(cargo, options: WireJson.Options), "expiring-cargo");
        var id = (await ReadAsync(draft, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using var published = await SendAsync(client, HttpMethod.Post, Root + $"/cargo/{id}/publish", shipper.AccessToken,
            key: "publish-expiring-cargo", version: "\"1\"");
        await ReadAsync(published, HttpStatusCode.OK);
        Assert.True(await ScalarAsync<bool>(database, """
            UPDATE cargo.listings SET expires_at=clock_timestamp()-interval '1 second'
            WHERE id=$1 AND state='Published' RETURNING true
            """, id, CancellationToken.None));
        using var catalog = await SendAsync(client, HttpMethod.Get, Root + "/cargo/published/summary", driver.AccessToken);
        Assert.DoesNotContain((await ReadAsync(catalog, HttpStatusCode.OK)).GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == id);
        Assert.True(await ScalarAsync<bool>(database, """
            WITH aged AS (
                UPDATE tracking.samples SET recorded_at=clock_timestamp()-interval '31 days'
                WHERE trip_id=$1 RETURNING 1
            )
            UPDATE tracking.latest_positions SET recorded_at=clock_timestamp()-interval '31 days'
            WHERE trip_id=$1 AND EXISTS (SELECT 1 FROM aged) RETURNING true
            """, tripId, CancellationToken.None));
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT EXISTS (SELECT 1 FROM matching.cargo_candidates c JOIN platform.outbox o ON o.aggregate_id=c.cargo_id
            WHERE c.cargo_id=$1 AND o.routing_key='cargo.expired.v1' AND NOT c.published AND c.version=o.aggregate_version)
            """, id, ct));
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT NOT EXISTS (SELECT 1 FROM tracking.samples WHERE trip_id=$1)
                AND NOT EXISTS (SELECT 1 FROM tracking.latest_positions WHERE trip_id=$1)
            """, tripId, ct));
    }

    private static async Task CheckBrokerAsync(IServiceProvider services, Guid orderId)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT NOT EXISTS (SELECT 1 FROM platform.outbox WHERE aggregate_id=$1 AND published_at IS NULL)
            """, orderId, ct));
        var rabbit = await services.GetRequiredService<RabbitMqConnection>().GetAsync(CancellationToken.None);
        await using var channel = await rabbit.CreateChannelAsync();
        foreach (var queue in new[] { "mongo-projections-v1", "notifications-v1", BrokerTopology.MatchingCargo,
            BrokerTopology.MatchingCommands, BrokerTopology.MatchingInputs, BrokerTopology.TrackingAccess })
        {
            var status = await channel.QueueDeclarePassiveAsync($"waycargo.{queue}.dlq");
            Assert.Equal(0u, status.MessageCount);
        }
    }

    private static async Task ReplayStaleCargoEventAsync(IServiceProvider services, NpgsqlDataSource database,
        Guid cargoId, IMongoCollection<CargoCardDocument> cards)
    {
        var body = await ScalarAsync<string>(database, """
            SELECT body FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='cargo.published.v1'
            """, cargoId, CancellationToken.None);
        var stale = JsonSerializer.Deserialize<IntegrationEvent<CargoChanged>>(Assert.IsType<string>(body), WireJson.Options)!;
        var replay = stale with { EventId = Guid.CreateVersion7() };
        await services.GetRequiredService<RabbitMqPublisher>().PublishAsync(OutboxMessage.FromEvent(replay), CancellationToken.None);
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT EXISTS (SELECT 1 FROM platform.inbox WHERE event_id=$1 AND consumer='matching-cargo-v1')
              AND EXISTS (SELECT 1 FROM notifications.notifications WHERE event_id=$1)
            """, replay.EventId, ct));
        Assert.False(await ScalarAsync<bool>(database,
            "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", cargoId, CancellationToken.None));
        var card = await cards.Find(document => document.Id == cargoId).SingleAsync();
        Assert.Null(card.Card);
        Assert.True(card.Version > replay.AggregateVersion);
    }

    private static async Task EventuallyAsync(Func<CancellationToken, Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!await condition(timeout.Token))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
    }

    private static async Task<T?> ScalarAsync<T>(NpgsqlDataSource database, string sql, Guid id, CancellationToken ct)
    {
        await using var command = database.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return await command.ExecuteScalarAsync(ct) is T result ? result : default;
    }

    private static async Task DeliverAsync(HttpClient client, NpgsqlDataSource database, string certificateHash,
        Guid tripId, Guid orderId, SessionResponse driver, SessionResponse shipper, SessionResponse admin)
    {
        var tripPath = Root + $"/trips/{tripId}";
        var orderPath = Root + $"/orders/{orderId}";
        var (evidenceId, deliveryTag, endStop) = await ReachDeliveredAsync(client, tripId, orderId, driver);

        var sample = new GpsSample(Guid.NewGuid(), DateTimeOffset.UtcNow, 54, 101.15, 5);
        using var recorded = await SendAsync(client, HttpMethod.Post, tripPath + "/gps/batches", driver.AccessToken,
            JsonContent.Create(new GpsBatch([sample]), options: WireJson.Options));
        Assert.Equal(1, (await ReadAsync(recorded, HttpStatusCode.OK)).GetProperty("inserted").GetInt32());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {shipper.AccessToken}");
        socket.Options.RemoteCertificateValidationCallback = (_, peer, _, _) =>
            peer is not null && peer.GetCertHashString() == certificateHash;
        await socket.ConnectAsync(new UriBuilder(client.BaseAddress!) { Scheme = "wss", Path = "/hubs/tracking" }.Uri, ct);
        await SendFrameAsync(socket, """{"protocol":"json","version":1}""", ct);
        Assert.Empty((await ReadFrameAsync(socket, ct)).EnumerateObject());
        await SendFrameAsync(socket,
            $$"""{"type":4,"invocationId":"1","target":"WatchOrder","arguments":["{{orderId}}"]}""", ct);
        var item = await ReadFrameAsync(socket, ct);
        Assert.Equal(2, item.GetProperty("type").GetInt32());
        Assert.Equal(sample.ClientSampleId, item.GetProperty("item").GetProperty("position").GetProperty("clientSampleId").GetGuid());

        using var evidence = await SendAsync(client, HttpMethod.Get, Root + $"/documents/{evidenceId}/download-url", shipper.AccessToken);
        var link = (await ReadAsync(evidence, HttpStatusCode.OK)).GetProperty("url").GetString();
        using var downloaded = await client.GetAsync(link);
        Assert.Equal(HttpStatusCode.OK, downloaded.StatusCode);

        var disputeEvidence = await UploadDocumentAsync(client, shipper, "DisputeEvidence", orderId);
        using var opened = await SendAsync(client, HttpMethod.Post, orderPath + "/disputes", shipper.AccessToken,
            JsonContent.Create(new { reason = "Synthetic incident", evidenceIds = new[] { disputeEvidence } }), "dispute", deliveryTag);
        var disputeId = (await ReadAsync(opened, HttpStatusCode.Created)).GetProperty("id").GetGuid();

        Assert.True(await ScalarAsync<bool>(database, """
            UPDATE orders.orders SET auto_close_at=clock_timestamp()-interval '1 hour',
                snapshot=jsonb_set(snapshot,'{deliveredAt}',to_jsonb(
                    to_char((clock_timestamp()-interval '73 hours') AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"')))
            WHERE id=$1 AND state='Delivered' RETURNING true
            """, orderId, ct));
        // Allow several configured Worker sweep intervals to pass with the order overdue.
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        using var disputed = await SendAsync(client, HttpMethod.Get, orderPath, shipper.AccessToken);
        var blocked = await ReadAsync(disputed, HttpStatusCode.OK);
        Assert.True(blocked.GetProperty("hasOpenDispute").GetBoolean());
        Assert.Equal("Delivered", blocked.GetProperty("order").GetProperty("state").GetString());
        using var resolved = await SendAsync(client, HttpMethod.Post, Root + $"/admin/disputes/{disputeId}/resolve",
            admin.AccessToken, JsonContent.Create(new { resolution = "Synthetic dispute resolved" }), "resolve", opened.Headers.ETag!.Tag);
        await ReadAsync(resolved, HttpStatusCode.OK);

        var completion = await ReadFrameAsync(socket, ct);
        Assert.Equal(3, completion.GetProperty("type").GetInt32());
        // A poll that notices the access loss independently completes with NotFound.
        Assert.False(completion.TryGetProperty("error", out _));
        using var hidden = await SendAsync(client, HttpMethod.Get, orderPath + "/tracking/latest", shipper.AccessToken);
        await ReadAsync(hidden, HttpStatusCode.NotFound);
        using var closed = await SendAsync(client, HttpMethod.Get, orderPath, shipper.AccessToken);
        Assert.Equal("Closed", (await ReadAsync(closed, HttpStatusCode.OK)).GetProperty("order").GetProperty("state").GetString());
        await CheckGpsFinishRaceAsync(client, database, tripPath, tripId, endStop, driver);
    }

    private static async Task<(Guid EvidenceId, string DeliveryTag, Guid EndStop)> ReachDeliveredAsync(
        HttpClient client, Guid tripId, Guid orderId, SessionResponse driver,
        Func<string, string, Task>? assertEarlyFinishBlocked = null)
    {
        var tripPath = Root + $"/trips/{tripId}";
        var orderPath = Root + $"/orders/{orderId}";
        using var planned = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        await ReadAsync(planned, HttpStatusCode.OK);
        using var activation = await SendAsync(client, HttpMethod.Post, tripPath + "/activate", driver.AccessToken,
            key: "activate", version: planned.Headers.ETag!.Tag);
        var active = (await ReadAsync(activation, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        if (assertEarlyFinishBlocked is not null)
            await assertEarlyFinishBlocked(activation.Headers.ETag!.Tag, ErrorCodes.TripOrdersOutstanding);
        var stops = active.Plan!.Stops.Select(item => item.Stop).ToArray();
        using var started = await SendAsync(client, HttpMethod.Post, tripPath + $"/stops/{stops[0].Id}/complete",
            driver.AccessToken, key: "complete-start", version: activation.Headers.ETag!.Tag);
        await ReadAsync(started, HttpStatusCode.OK);
        Guid pickup = Assert.Single(stops, stop => stop.Kind == StopKind.Pickup).Id;
        Guid dropoff = Assert.Single(stops, stop => stop.Kind == StopKind.Delivery).Id;
        using var loaded = await SendAsync(client, HttpMethod.Post, orderPath + "/loaded", driver.AccessToken,
            JsonContent.Create(new OrderStopRequest(pickup)), "loaded", "\"1\"");
        Assert.Equal("Loaded", (await ReadAsync(loaded, HttpStatusCode.OK)).GetProperty("state").GetString());
        if (assertEarlyFinishBlocked is not null)
        {
            using var tripWithCargo = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
            await ReadAsync(tripWithCargo, HttpStatusCode.OK);
            await assertEarlyFinishBlocked(tripWithCargo.Headers.ETag!.Tag, ErrorCodes.TripCargoOnboard);
        }
        using var inTransit = await SendAsync(client, HttpMethod.Post, orderPath + "/in-transit", driver.AccessToken,
            key: "in-transit", version: loaded.Headers.ETag!.Tag);
        Assert.Equal("InTransit", (await ReadAsync(inTransit, HttpStatusCode.OK)).GetProperty("state").GetString());
        var evidenceId = await UploadDocumentAsync(client, driver, "DeliveryEvidence", orderId);
        using var delivered = await SendAsync(client, HttpMethod.Post, orderPath + "/delivered", driver.AccessToken,
            JsonContent.Create(new OrderStopRequest(dropoff, evidenceId)), "delivered", inTransit.Headers.ETag!.Tag);
        Assert.Equal("Delivered", (await ReadAsync(delivered, HttpStatusCode.OK)).GetProperty("state").GetString());
        return (evidenceId, delivered.Headers.ETag!.Tag, stops[^1].Id);
    }

    private static async Task CheckReviewAndNotificationsAsync(HttpClient client, Guid orderId, SessionResponse driver,
        SessionResponse shipper, SessionResponse admin)
    {
        using var review = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{orderId}/review", shipper.AccessToken,
            JsonContent.Create(new { rating = 5, comment = "Synthetic review" }), "review");
        Guid reviewId = (await ReadAsync(review, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var publicReview = Root + $"/drivers/{driver.Profile.Id}/reviews/{reviewId}";
        using var visible = await client.GetAsync(publicReview);
        await ReadAsync(visible, HttpStatusCode.OK);
        using var moderated = await SendAsync(client, HttpMethod.Post, Root + $"/admin/reviews/{reviewId}/moderate",
            admin.AccessToken, JsonContent.Create(new { hidden = true, reason = "Synthetic moderation" }),
            "moderation", review.Headers.ETag!.Tag);
        await ReadAsync(moderated, HttpStatusCode.OK);
        using var hidden = await client.GetAsync(publicReview);
        await ReadAsync(hidden, HttpStatusCode.NotFound);

        await EventuallyAsync(async ct =>
        {
            using var notifications = await SendAsync(client, HttpMethod.Get, Root + "/notifications", shipper.AccessToken);
            var items = (await ReadAsync(notifications, HttpStatusCode.OK)).GetProperty("items");
            return items.EnumerateArray().Any(item => item.GetProperty("resourceId").GetGuid() == orderId &&
                item.GetProperty("type").GetString() == OrdersEventTypes.OrderClosed);
        });
        foreach (var path in new[] { "/admin/users", "/admin/orders", "/admin/audit" })
        {
            using var response = await SendAsync(client, HttpMethod.Get, Root + path, admin.AccessToken);
            Assert.NotEmpty((await ReadAsync(response, HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
        }
    }

    private static async Task CheckGpsFinishRaceAsync(HttpClient client, NpgsqlDataSource database, string tripPath,
        Guid tripId, Guid endStop, SessionResponse driver)
    {
        using var latest = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        await ReadAsync(latest, HttpStatusCode.OK);
        using var end = await SendAsync(client, HttpMethod.Post, tripPath + $"/stops/{endStop}/complete",
            driver.AccessToken, key: "complete-end", version: latest.Headers.ETag!.Tag);
        await ReadAsync(end, HttpStatusCode.OK);

        await using var connection = await database.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var lockTrip = new NpgsqlCommand("SELECT 1 FROM trips.trips WHERE id=$1 FOR UPDATE", connection, transaction);
        lockTrip.Parameters.Add(new NpgsqlParameter { Value = tripId });
        Assert.Equal(1, await lockTrip.ExecuteScalarAsync());
        var finish = SendAsync(client, HttpMethod.Post, tripPath + "/finish", driver.AccessToken,
            key: "finish-race", version: end.Headers.ETag!.Tag);
        await EventuallyAsync(ct => IsWaitingAsync("%SELECT * FROM trips.trips WHERE%FOR UPDATE%", ct));

        var sample = new GpsSample(Guid.NewGuid(), DateTimeOffset.UtcNow, 54, 101.2, 5);
        var write = SendAsync(client, HttpMethod.Post, tripPath + "/gps/batches", driver.AccessToken,
            JsonContent.Create(new GpsBatch([sample]), options: WireJson.Options));
        await EventuallyAsync(async ct => write.IsCompleted || await IsWaitingAsync("%FROM identity.users u%FOR UPDATE OF u%", ct));
        await transaction.CommitAsync();
        using var finished = await finish;
        Assert.Equal("Completed", (await ReadAsync(finished, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var denied = await write;
        await ReadAsync(denied, HttpStatusCode.Conflict);
        Assert.False(await ScalarAsync<bool>(database, """
            SELECT EXISTS (SELECT 1 FROM tracking.samples WHERE client_sample_id=$1)
            """, sample.ClientSampleId, CancellationToken.None));

        async Task<bool> IsWaitingAsync(string query, CancellationToken ct)
        {
            await using var probe = database.CreateCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname=current_database() AND wait_event_type='Lock' AND query LIKE $1)
                """);
            probe.Parameters.Add(new NpgsqlParameter { Value = query });
            return await probe.ExecuteScalarAsync(ct) is true;
        }
    }

    private static Task SendFrameAsync(ClientWebSocket socket, string json, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json + '\u001e')), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonElement> ReadFrameAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (true)
        {
            using var frame = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                Assert.Equal(WebSocketMessageType.Text, result.MessageType);
                frame.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            foreach (var json in Encoding.UTF8.GetString(frame.ToArray()).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
            {
                using var message = JsonDocument.Parse(json);
                if (!message.RootElement.TryGetProperty("type", out var type) || type.GetInt32() != 6)
                    return message.RootElement.Clone();
            }
        }
    }

    private static async Task<long> CountOrdersAsync(NpgsqlDataSource database, Guid cargoId)
    {
        await using var command = database.CreateCommand("SELECT count(*) FROM orders.orders WHERE cargo_id=$1");
        command.Parameters.Add(new NpgsqlParameter { Value = cargoId });
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<(Guid Application, Guid Recommendation)> CreateApplicationAsync(HttpClient client,
        Guid cargoId, Guid tripId, SessionResponse driver, string attempt, Func<Guid, Task>? afterQueued = null)
    {
        var (_, recommendation) = await ComputeRecommendationAsync(client, cargoId, tripId, driver, attempt, afterQueued);
        return (await SubmitRecommendationAsync(client, driver, recommendation, attempt), recommendation);
    }

    private static async Task<(Guid Job, Guid Recommendation)> ComputeRecommendationAsync(HttpClient client,
        Guid cargoId, Guid tripId, SessionResponse driver, string attempt, Func<Guid, Task>? afterQueued = null)
    {
        using var queued = await SendAsync(client, HttpMethod.Post, Root + $"/trips/{tripId}/matching-jobs",
            driver.AccessToken, key: "compute-" + attempt);
        Guid jobId = (await ReadAsync(queued, HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
        if (afterQueued is not null)
            await afterQueued(jobId);
        await EventuallyAsync(async ct =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Root + $"/matching-jobs/{jobId}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", driver.AccessToken);
            using var response = await client.SendAsync(request, ct);
            var job = await ReadAsync(response, HttpStatusCode.OK);
            var state = job.GetProperty("state").GetString();
            if (state is not ("Queued" or "Running" or "Completed"))
            {
                Assert.Fail($"Matching job {jobId} ({attempt}) has state {state}, reason {job.GetProperty("reason")}, " +
                    $"version {job.GetProperty("version")}, processed {job.GetProperty("processed")}, " +
                    $"rejected {job.GetProperty("rejected")}.");
            }
            return state == "Completed";
        });
        using var results = await SendAsync(client, HttpMethod.Get, Root + $"/matching-jobs/{jobId}/recommendations", driver.AccessToken);
        var page = await ReadAsync(results, HttpStatusCode.OK);
        var choice = Assert.Single(page.GetProperty("items").EnumerateArray(), item => item.GetProperty("cargoId").GetGuid() == cargoId);
        return (jobId, choice.GetProperty("id").GetGuid());
    }

    private static async Task<Guid> SubmitRecommendationAsync(HttpClient client, SessionResponse driver,
        Guid recommendationId, string attempt)
    {
        using var submitted = await SendAsync(client, HttpMethod.Post, Root + "/transport-applications", driver.AccessToken,
            JsonContent.Create(new { recommendationId }), "submit-" + attempt);
        return (await ReadAsync(submitted, HttpStatusCode.Created)).GetProperty("id").GetGuid();
    }

    private static async Task ReplayCommandAsync(IServiceProvider services, NpgsqlDataSource database, Guid job)
    {
        const string publishedCommand = """
            SELECT body FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='matching.compute.v1'
                AND published_at IS NOT NULL
            """;
        string? body = null;
        await EventuallyAsync(async ct =>
        {
            body = await ScalarAsync<string>(database, publishedCommand, job, ct);
            return body is not null;
        });
        var id = await ScalarAsync<Guid>(database, """
            SELECT message_id FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='matching.compute.v1'
            """, job, CancellationToken.None);
        Assert.NotEqual(Guid.Empty, id);
        await services.GetRequiredService<RabbitMqPublisher>().PublishAsync(
            new(id, ComputeMatching.RoutingKey, job, null, null, body!), CancellationToken.None);
    }

    private static async Task<WebApplication> StartWorkerAsync()
    {
        var app = BuildWorker();
        await app.StartAsync();
        return app;
    }

    private static WebApplication BuildWorker(Action? onGeoapifyCall = null, string? replayScope = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? replayOverride = null,
        Action<IConfiguration>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(WorkerHost).Assembly.GetName().Name,
            EnvironmentName = "Development"
        });
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        ConfigureIntegration(builder, onGeoapifyCall, replayScope, replayOverride);
        configure?.Invoke(builder.Configuration);
        return WorkerHost.Build(builder);
    }

    private static async Task<WebApplication> StartAsync(Mailbox mail, X509Certificate2 certificate,
        string? jwtSigningKey = null, bool mongoUnavailable = false, Action? onGeoapifyCall = null, string? replayScope = null,
        Action<IConfiguration>? configure = null, HttpMessageHandler? descriptionReplay = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ApiHost).Assembly.GetName().Name,
            EnvironmentName = "Development"
        });
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.UseHttps(certificate)));
        ConfigureIntegration(builder, onGeoapifyCall, replayScope);
        configure?.Invoke(builder.Configuration);
        if (jwtSigningKey is not null)
            builder.Configuration["Identity:Jwt:SigningKey"] = jwtSigningKey;
        if (mongoUnavailable)
            builder.Configuration["Mongo:ConnectionString"] = "mongodb://127.0.0.1:1";
        builder.Services.AddSingleton<IIdentityMailer>(mail);
        if (descriptionReplay is not null)
        {
            builder.Configuration["GigaChat:Enabled"] = "true";
            builder.Configuration["GigaChat:AuthorizationKey"] = "synthetic";
            builder.Services.PostConfigure<HttpClientFactoryOptions>("GigaChat", options =>
                options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = descriptionReplay));
        }
        var app = ApiHost.Build(builder);
        await app.StartAsync();
        return app;
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=WayCargo API integration", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var addresses = new SubjectAlternativeNameBuilder();
        addresses.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(addresses.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), password: null);
    }

    private static HttpClient CreateClient(WebApplication app, X509Certificate2 certificate) =>
        new(new HttpClientHandler
        {
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) =>
                string.Equals(certificate.Thumbprint, peer?.Thumbprint, StringComparison.OrdinalIgnoreCase)
        })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };

    private static void ConfigureIntegration(WebApplicationBuilder builder, Action? onGeoapifyCall = null, string? replayScope = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? replayOverride = null)
    {
        builder.Configuration.AddInMemoryCollection(IntegrationSettings());
        if (replayScope is not null)
        {
            builder.Configuration["Geoapify:BudgetScope"] = replayScope;
            builder.Configuration["Geoapify:RequestsPerSecond"] = "3";
        }
        builder.Services.PostConfigure<HttpClientFactoryOptions>("WayCargo.Routing.Geoapify", options =>
            options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler =
                new Replay(onGeoapifyCall, replayScope is not null, replayOverride)));
    }

    internal static Dictionary<string, string?> IntegrationSettings() =>
        new()
        {
            ["ConnectionStrings:Postgres"] = Setting("Postgres"),
            ["ConnectionStrings:Redis"] = Setting("Redis"),
            ["Mongo:ConnectionString"] = Setting("Mongo"),
            ["Mongo:Database"] = "waycargo_ab012_integration",
            ["RabbitMq:Uri"] = Setting("RabbitMq"),
            ["Tracking:SubscriptionPollSeconds"] = "10",
            ["Tracking:CleanupIntervalSeconds"] = "1",
            ["Orders:SweepInterval"] = "00:00:01",
            ["Cargo:ExpiryInterval"] = "00:00:01",
            ["Documents:S3:ServiceUrl"] = Setting("S3"),
            ["Documents:S3:Bucket"] = Setting("S3_BUCKET") ?? "waycargo-documents",
            ["Documents:S3:AccessKey"] = Setting("S3_ACCESS_KEY"),
            ["Documents:S3:SecretKey"] = Setting("S3_SECRET_KEY"),
            ["Documents:SweepInterval"] = "00:00:01",
            ["Identity:Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Geoapify:ApiKey"] = "synthetic-replay",
            ["Geoapify:BudgetScope"] = "ab012-integration",
            ["Geoapify:RequestsPerSecond"] = "100",
            ["Geoapify:CacheTtl"] = "00:02:00",
            ["Geoapify:DailyCreditBudget"] = "1000"
        };

    private static async Task<SessionResponse> RegisterAsync(HttpClient client, Mailbox mail, BusinessRole role)
    {
        var email = Email();
        using var registration = await SendAsync(client, HttpMethod.Post, Root + "/auth/register",
            body: JsonContent.Create(new RegisterRequest(email, Password, "Synthetic account", [role]), options: WireJson.Options));
        Assert.Equal(HttpStatusCode.Accepted, registration.StatusCode);
        var message = mail.Messages[email];
        using var verified = await SendAsync(client, HttpMethod.Post, Root + "/auth/verify-email",
            body: JsonContent.Create(new VerifyEmailRequest(message.UserId, message.Token!)));
        Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        using var login = await LoginAsync(client, email);
        var session = await SessionAsync(login);
        if (role != BusinessRole.Shipper)
            return session;

        var cookies = login.Headers.GetValues("Set-Cookie").ToArray();
        var refresh = Assert.Single(cookies, value => value.StartsWith("__Secure-wc-refresh=", StringComparison.Ordinal));
        Assert.Contains("secure", refresh, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", refresh, StringComparison.OrdinalIgnoreCase);
        var csrf = Assert.Single(cookies, value => value.StartsWith("wc-csrf=", StringComparison.Ordinal));
        var refreshPair = refresh.Split(';', 2)[0];
        var csrfPair = csrf.Split(';', 2)[0];
        var csrfToken = csrfPair.Split('=', 2)[1];
        var origin = client.BaseAddress!.GetLeftPart(UriPartial.Authority);

        using var missingCsrf = await RefreshAsync(client, origin, refreshPair, csrfPair, null);
        Assert.Equal("Forbidden", (await ReadAsync(missingCsrf, HttpStatusCode.Forbidden)).GetProperty("code").GetString());
        using var crossOrigin = await RefreshAsync(client, "https://foreign.example.test", refreshPair, csrfPair, csrfToken);
        Assert.Equal("Forbidden", (await ReadAsync(crossOrigin, HttpStatusCode.Forbidden)).GetProperty("code").GetString());
        using var rotated = await RefreshAsync(client, origin, refreshPair, csrfPair, csrfToken);
        var renewed = await SessionAsync(rotated);
        var rotatedCookie = Assert.Single(rotated.Headers.GetValues("Set-Cookie"),
            value => value.StartsWith("__Secure-wc-refresh=", StringComparison.Ordinal));
        Assert.NotEqual(refreshPair, rotatedCookie.Split(';', 2)[0]);
        return renewed;
    }

    private static async Task<HttpResponseMessage> RefreshAsync(HttpClient client, string origin, string refreshPair,
        string csrfPair, string? csrfToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Root + "/auth/refresh");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Cookie", $"{refreshPair}; {csrfPair}");
        if (csrfToken is not null)
            request.Headers.Add("X-CSRF-Token", csrfToken);
        return await client.SendAsync(request);
    }

    private static async Task<SessionResponse> SignInAdministratorAsync(HttpClient client, IServiceProvider services)
    {
        var email = Email();
        var admin = await services.GetRequiredService<AccountAdministration>()
            .ProvisionAdministratorAsync(email, Password, "Synthetic administrator", CancellationToken.None);
        Assert.True(admin.IsSuccess);
        using var missingMfa = await LoginAsync(client, email);
        Assert.Equal("MfaRequired", (await ReadAsync(missingMfa, HttpStatusCode.Unauthorized)).GetProperty("code").GetString());
        var code = Totp.Code(admin.Value.AuthenticatorKey, DateTimeOffset.UtcNow);
        using var login = await LoginAsync(client, email, code);
        return await SessionAsync(login);
    }

    private static async Task ApproveDocumentAsync(HttpClient client, SessionResponse driver, SessionResponse admin,
        string purpose, Guid subject)
    {
        var id = await UploadDocumentAsync(client, driver, purpose, subject);
        using var approved = await SendAsync(client, HttpMethod.Post, Root + $"/admin/documents/{id}/approve",
            admin.AccessToken, key: $"approve:{id:D}", version: "\"1\"");
        await ReadAsync(approved, HttpStatusCode.OK);
    }

    private static async Task<Guid> UploadDocumentAsync(HttpClient client, SessionResponse driver, string purpose, Guid subject)
    {
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(purpose), "purpose");
        multipart.Add(new StringContent(subject.ToString()), "subjectId");
        var file = new ByteArrayContent("%PDF-1.7 synthetic"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        multipart.Add(file, "file", "synthetic.pdf");
        using var upload = await SendAsync(client, HttpMethod.Post, Root + "/documents", driver.AccessToken, multipart,
            $"{purpose}:{subject:D}");
        return (await ReadAsync(upload, HttpStatusCode.Created)).GetProperty("id").GetGuid();
    }

    private static string Email() => $"ab01-{Guid.NewGuid():N}@example.test";

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string? code = null) =>
        SendAsync(client, HttpMethod.Post, Root + "/auth/login", body: JsonContent.Create(new LoginRequest(email, Password, code)));

    private static async Task<SessionResponse> SessionAsync(HttpResponseMessage response)
    {
        var json = await ReadAsync(response, HttpStatusCode.OK);
        return json.Deserialize<SessionResponse>(WireJson.Options)!;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
        string? jwt = null, HttpContent? body = null, string? key = null, string? version = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        if (jwt is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        if (version is not null) request.Headers.IfMatch.ParseAdd(version);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.StatusCode == expected,
            $"Expected {(int)expected}, received {(int)response.StatusCode}. " +
            (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("code", out var code) ? code.GetString() : string.Empty));
        return json;
    }

    private sealed class Mailbox : IIdentityMailer
    {
        public Dictionary<string, IdentityMail> Messages { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task SendAsync(IdentityMail mail, CancellationToken ct)
        {
            Messages.Add(mail.To, mail);
            return Task.CompletedTask;
        }
    }

    private sealed class Replay(Action? onCall, bool useWaypoints,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? replayOverride) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            onCall?.Invoke();
            if (replayOverride is not null && await replayOverride(request, ct) is { } overridden)
                return overridden;
            string path = request.RequestUri!.AbsolutePath;
            HttpContent response = path switch
            {
                "/v1/geocode/search" => await FixtureAsync("geocode.json", ct),
                "/v1/routing" => await RouteAsync(request.RequestUri, ct),
                "/v1/routematrix" => await MatrixAsync(request, ct),
                _ => throw new InvalidOperationException("Unexpected Geoapify replay operation.")
            };
            return new(HttpStatusCode.OK) { Content = response };
        }

        private static async Task<HttpContent> FixtureAsync(string file, CancellationToken ct) =>
            Json(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Replay", file), ct));

        private async Task<HttpContent> RouteAsync(Uri uri, CancellationToken ct)
        {
            string[] waypoints = QueryHelpers.ParseQuery(uri.Query)["waypoints"].ToString().Split('|');
            if (waypoints.Length == 2 && !useWaypoints)
                return await FixtureAsync("routing-2-stops.json", ct);

            var points = waypoints.Select(waypoint => waypoint.Split(',').Reverse()
                .Select(value => double.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray()).ToArray();
            var lines = points.Zip(points.Skip(1), (left, right) => new[] { left, right }).ToArray();
            var legs = lines.Select(_ => new { distance = 5000, time = 600 }).ToArray();
            return JsonContent.Create(new
            {
                type = "FeatureCollection",
                features = new[]
                {
                    new
                    {
                        type = "Feature",
                        properties = new
                        {
                            mode = "truck", distance = legs.Sum(leg => leg.distance), distance_units = "meters",
                            time = legs.Sum(leg => leg.time), ferry = false, toll = false, country_code = new[] { "ru" }, legs
                        },
                        geometry = new { type = "MultiLineString", coordinates = lines }
                    }
                }
            });
        }

        private static async Task<HttpContent> MatrixAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            int sources = body.GetProperty("sources").GetArrayLength();
            int targets = body.GetProperty("targets").GetArrayLength();
            var rows = Enumerable.Range(0, sources).Select(source => Enumerable.Range(0, targets).Select(target => new
            {
                source_index = source, target_index = target, distance = 5000 + 100 * source, time = 600 + 10 * target
            }));
            return JsonContent.Create(new { sources_to_targets = rows });
        }
    }
}
