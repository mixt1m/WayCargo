using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Presentation;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Presentation;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Matching.Infrastructure;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Presentation;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.TestKit;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Platform.Tests;

public sealed class ApiCompositionFactAttribute : FactAttribute
{
    public ApiCompositionFactAttribute()
    {
        string[] required = ["Postgres", "Redis", "Mongo", "S3", "S3_ACCESS_KEY", "S3_SECRET_KEY"];
        if (required.Any(key => string.IsNullOrWhiteSpace(ApiCompositionTests.Setting(key))))
            Skip = "Configure WAYCARGO_API_TEST_* against the isolated migrated integration stack.";
    }
}

public sealed class ApiCompositionTests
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
    public async Task ProductionHostServesOpenApiAndUsesAuthoritativeIdentityAndModuleAdapters()
    {
        var mail = new Mailbox();
        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=WayCargo API integration", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var addresses = new SubjectAlternativeNameBuilder();
        addresses.AddIpAddress(IPAddress.Loopback);
        certificateRequest.CertificateExtensions.Add(addresses.Build());
        using var generated = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), password: null);
        await using var app = await StartAsync(mail, certificate);
        using var client = new HttpClient(new HttpClientHandler
        {
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) =>
                string.Equals(certificate.Thumbprint, peer?.Thumbprint, StringComparison.OrdinalIgnoreCase)
        })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        using var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var description = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = description.RootElement.GetProperty("paths");
        foreach (var route in new[] { "/auth/login", "/cargo", "/vehicles", "/trips", "/geo/search",
                     "/matching-jobs/{id}", "/transport-applications", "/orders/{id}/history", "/documents",
                     "/orders/{orderId}/tracking/latest", "/notifications", "/drivers/{id}/reviews", "/disputes/{id}" })
            Assert.True(paths.TryGetProperty(Root + route, out _), route);
        Assert.True(paths.GetProperty(Root + "/geo/search").GetProperty("get").TryGetProperty("security", out _));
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

        var origin = new Place(new(54, 101), "Synthetic pickup", "Asia/Irkutsk");
        var to = new Place(new(54, 101.2), "Synthetic delivery", "Asia/Irkutsk");
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddMinutes(-5);
        var end = start.AddHours(5);
        var pickupPlace = origin with { Location = new(54, 101.05) };
        var deliveryPlace = to with { Location = new(54, 101.15) };
        var cargo = new CargoForm("Synthetic cargo", new(pickupPlace, "Example City", new(start, start.AddHours(1)), 120),
            new(deliveryPlace, "Example Town", new(start.AddHours(1), end), 120),
            [new(1, "Cuboid", 250m, [Orientation.XYZ], false, true, true, [], [], Size: new(1200, 800, 900))],
            new(18000m, "RUB"));
        using var draft = await SendAsync(client, HttpMethod.Post, Root + "/cargo", shipper.AccessToken,
            JsonContent.Create(cargo, options: WireJson.Options), "cargo");
        var cargoId = (await ReadAsync(draft, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using var published = await SendAsync(client, HttpMethod.Post, Root + $"/cargo/{cargoId}/publish", shipper.AccessToken,
            Json("{}"), "publish", "\"1\"");
        Assert.Equal("Published", (await ReadAsync(published, HttpStatusCode.OK)).GetProperty("state").GetString());

        var trip = new TripInput(vehicleId, start, end,
            [new(null, StopKind.Start, new(origin, new(start, end), 0)),
             new(null, StopKind.End, new(to, new(start, end), 0))], [], FrozenHorizonSeconds: 0);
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
        await CheckApprovalAsync(client, services, cargoId, tripId, otherTripId, shipper, driver, otherDriver);
        using var suspended = await SendAsync(client, HttpMethod.Post, Root + $"/admin/users/{otherDriver.Profile.Id}/suspend",
            admin.AccessToken, Json("""{"reason":"Synthetic suspension"}"""), "suspend",
            VersionETag.Format(otherDriver.Profile.Version));
        await ReadAsync(suspended, HttpStatusCode.OK);
        using var suspendedLookup = await SendAsync(client, HttpMethod.Get, Root + "/geo/search?text=Synthetic",
            otherDriver.AccessToken);
        Assert.Equal("AccountSuspended", (await ReadAsync(suspendedLookup, HttpStatusCode.Forbidden)).GetProperty("code").GetString());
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

    private static async Task CheckApprovalAsync(HttpClient client, IServiceProvider services, Guid cargoId,
        Guid tripId, Guid otherTripId, SessionResponse shipper, SessionResponse driver, SessionResponse otherDriver)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        await ProjectCargoAsync(services, database, cargoId, CargoEventTypes.Published);
        var (first, recommendation) = await CreateApplicationAsync(client, services, database, cargoId, tripId, driver, "first");
        var (second, _) = await CreateApplicationAsync(client, services, database, cargoId, otherTripId, otherDriver, "first");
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

        await ProjectCargoAsync(services, database, cargoId, CargoEventTypes.Republished);
        var (next, _) = await CreateApplicationAsync(client, services, database, cargoId, tripId, driver, "next");
        using var approved = await SendAsync(client, HttpMethod.Post, approval + next + "/approve", shipper.AccessToken,
            key: "confirm-delivery-order", version: "\"1\"");
        Guid deliveryOrderId = (await ReadAsync(approved, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await DeliverAsync(client, tripId, deliveryOrderId, driver, shipper);
        using var completedCargo = await SendAsync(client, HttpMethod.Get, cargoPath, shipper.AccessToken);
        Assert.Equal("Completed", (await ReadAsync(completedCargo, HttpStatusCode.OK)).GetProperty("state").GetString());
    }

    private static async Task ProjectCargoAsync(IServiceProvider services, NpgsqlDataSource database, Guid cargoId,
        string routingKey)
    {
        var message = await ReadOutboxAsync<IntegrationEvent<CargoChanged>>(database, cargoId, routingKey);
        var unit = services.GetRequiredService<PostgresUnitOfWork>();
        await unit.ExecuteAsync(async ct =>
        {
            Assert.True(await services.GetRequiredService<PostgresInbox>().TryRecordAsync("matching-cargo", message.EventId, ct));
            await services.GetRequiredService<CandidateProjection>().ApplyAsync(message, unit.RequireTransaction(), ct);
            return true;
        }, CancellationToken.None);
    }

    private static async Task DeliverAsync(HttpClient client, Guid tripId, Guid orderId, SessionResponse driver,
        SessionResponse shipper)
    {
        var tripPath = Root + $"/trips/{tripId}";
        var orderPath = Root + $"/orders/{orderId}";
        using var planned = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        await ReadAsync(planned, HttpStatusCode.OK);
        using var activation = await SendAsync(client, HttpMethod.Post, tripPath + "/activate", driver.AccessToken,
            key: "activate", version: planned.Headers.ETag!.Tag);
        var active = (await ReadAsync(activation, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        var stops = active.Plan!.Stops.Select(item => item.Stop).ToArray();
        using var started = await SendAsync(client, HttpMethod.Post, tripPath + $"/stops/{stops[0].Id}/complete",
            driver.AccessToken, key: "complete-start", version: activation.Headers.ETag!.Tag);
        await ReadAsync(started, HttpStatusCode.OK);
        Guid pickup = Assert.Single(stops, stop => stop.Kind == StopKind.Pickup).Id;
        Guid dropoff = Assert.Single(stops, stop => stop.Kind == StopKind.Delivery).Id;
        using var loaded = await SendAsync(client, HttpMethod.Post, orderPath + "/loaded", driver.AccessToken,
            JsonContent.Create(new OrderStopRequest(pickup)), "loaded", "\"1\"");
        Assert.Equal("Loaded", (await ReadAsync(loaded, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var inTransit = await SendAsync(client, HttpMethod.Post, orderPath + "/in-transit", driver.AccessToken,
            key: "in-transit", version: "\"2\"");
        Assert.Equal("InTransit", (await ReadAsync(inTransit, HttpStatusCode.OK)).GetProperty("state").GetString());
        var evidenceId = await UploadDocumentAsync(client, driver, "DeliveryEvidence", orderId);
        using var delivered = await SendAsync(client, HttpMethod.Post, orderPath + "/delivered", driver.AccessToken,
            JsonContent.Create(new OrderStopRequest(dropoff, evidenceId)), "delivered", "\"3\"");
        Assert.Equal("Delivered", (await ReadAsync(delivered, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var closed = await SendAsync(client, HttpMethod.Post, orderPath + "/close", shipper.AccessToken,
            key: "close", version: "\"4\"");
        Assert.Equal("Closed", (await ReadAsync(closed, HttpStatusCode.OK)).GetProperty("state").GetString());
    }

    private static async Task<long> CountOrdersAsync(NpgsqlDataSource database, Guid cargoId)
    {
        await using var command = database.CreateCommand("SELECT count(*) FROM orders.orders WHERE cargo_id=$1");
        command.Parameters.Add(new NpgsqlParameter { Value = cargoId });
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<(Guid Application, Guid Recommendation)> CreateApplicationAsync(HttpClient client,
        IServiceProvider services, NpgsqlDataSource database, Guid cargoId, Guid tripId, SessionResponse driver, string attempt)
    {
        using var queued = await SendAsync(client, HttpMethod.Post, Root + $"/trips/{tripId}/matching-jobs",
            driver.AccessToken, key: "compute-" + attempt);
        Guid jobId = (await ReadAsync(queued, HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
        var compute = await ReadOutboxAsync<ComputeMatching>(database, jobId, ComputeMatching.RoutingKey);
        await services.GetRequiredService<ComputeHandler>().HandleAsync(compute, CancellationToken.None);
        using var results = await SendAsync(client, HttpMethod.Get, Root + $"/matching-jobs/{jobId}/recommendations", driver.AccessToken);
        var page = await ReadAsync(results, HttpStatusCode.OK);
        var choice = Assert.Single(page.GetProperty("items").EnumerateArray(), item => item.GetProperty("cargoId").GetGuid() == cargoId);
        var recommendationId = choice.GetProperty("id").GetGuid();
        using var submitted = await SendAsync(client, HttpMethod.Post, Root + "/transport-applications", driver.AccessToken,
            JsonContent.Create(new { recommendationId }), "submit-" + attempt);
        return ((await ReadAsync(submitted, HttpStatusCode.Created)).GetProperty("id").GetGuid(), recommendationId);
    }

    private static async Task<T> ReadOutboxAsync<T>(NpgsqlDataSource database, Guid id, string routingKey)
    {
        await using var command = database.CreateCommand("SELECT body FROM platform.outbox WHERE aggregate_id=$1 AND routing_key=$2");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = routingKey });
        return JsonSerializer.Deserialize<T>(Assert.IsType<string>(await command.ExecuteScalarAsync()), WireJson.Options)!;
    }

    private static async Task<WebApplication> StartAsync(Mailbox mail, X509Certificate2 certificate)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ApiHost).Assembly.GetName().Name,
            EnvironmentName = "Development"
        });
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.UseHttps(certificate)));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = Setting("Postgres"),
            ["ConnectionStrings:Redis"] = Setting("Redis"),
            ["Mongo:ConnectionString"] = Setting("Mongo"),
            ["Documents:S3:ServiceUrl"] = Setting("S3"),
            ["Documents:S3:Bucket"] = Setting("S3_BUCKET") ?? "waycargo-documents",
            ["Documents:S3:AccessKey"] = Setting("S3_ACCESS_KEY"),
            ["Documents:S3:SecretKey"] = Setting("S3_SECRET_KEY"),
            ["Identity:Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Geoapify:ApiKey"] = "synthetic-replay",
            ["Geoapify:BudgetScope"] = $"api-test-{Guid.NewGuid():N}",
            ["Geoapify:RequestsPerSecond"] = "100",
            ["Geoapify:CacheTtl"] = "00:02:00",
            ["Geoapify:DailyCreditBudget"] = "1000"
        });
        builder.Services.AddSingleton<IIdentityMailer>(mail);
        builder.Services.PostConfigure<HttpClientFactoryOptions>("WayCargo.Routing.Geoapify", options =>
            options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new Replay()));
        var app = ApiHost.Build(builder);
        await app.StartAsync();
        return app;
    }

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
        using var upload = await SendAsync(client, HttpMethod.Post, Root + "/documents", driver.AccessToken, multipart, purpose);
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

    private sealed class Replay : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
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

        private static async Task<HttpContent> RouteAsync(Uri uri, CancellationToken ct)
        {
            string[] waypoints = QueryHelpers.ParseQuery(uri.Query)["waypoints"].ToString().Split('|');
            if (waypoints.Length == 2)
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
