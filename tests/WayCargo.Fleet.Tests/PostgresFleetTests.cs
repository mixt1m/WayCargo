using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Fleet.Application;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Fleet.Domain;
using WayCargo.Fleet.Infrastructure;
using WayCargo.Fleet.Presentation;

namespace WayCargo.Fleet.Tests;

public sealed class FleetPostgresFactAttribute : FactAttribute
{
    public FleetPostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYCARGO_FLEET_TEST_POSTGRES")))
        {
            Skip = "Set WAYCARGO_FLEET_TEST_POSTGRES to a dedicated PostgreSQL test database.";
        }
    }
}

public sealed class PostgresFleetTests
{
    private const string Vehicles = "/api/v1/vehicles";
    private const string Spec = """
        {"bodyKind":"Box","interior":{"lengthMm":4000,"widthMm":2000,"heightMm":2000},
         "door":{"leftMm":0,"bottomMm":20,"widthMm":1800,"heightMm":1900},
         "maxPayloadKg":"1000.000","maxGrossKg":"3500","exterior":null,"tareKg":"2500",
         "supports":[{"xmm":-300,"tareReactionKg":"1300","maxReactionKg":"2000"},
                     {"xmm":4000,"tareReactionKg":"1200","maxReactionKg":"2100"}],
         "operatingRange":null,"tags":[]}
        """;

    [FleetPostgresFact]
    public async Task HttpEnforcesOwnershipVersionEligibilityAndReplay()
    {
        await using var server = await StartAsync();
        var state = server.State;
        using var api = JsonDocument.Parse(await server.Client.GetStringAsync("/openapi/v1.json"));
        var paths = api.RootElement.GetProperty("paths");
        var createOperation = paths.GetProperty(Vehicles).GetProperty("post");
        Assert.Contains(createOperation.GetProperty("parameters").EnumerateArray(),
            parameter => parameter.GetProperty("name").GetString() == "Idempotency-Key");
        var schemas = api.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.Equal("string", schemas.GetProperty("VehicleSpecSnapshot").GetProperty("properties")
            .GetProperty("version").GetProperty("type").GetString());
        var patch = paths.GetProperty(Vehicles + "/{id}").GetProperty("patch");
        Assert.Contains(patch.GetProperty("parameters").EnumerateArray(),
            parameter => parameter.GetProperty("name").GetString() == "If-Match");
        using var created = await SendAsync(server, HttpMethod.Post, Vehicles, state.Driver, Spec, "create");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("\"1\"", created.Headers.ETag?.Tag);
        var original = await SnapshotAsync(created);
        Assert.Equal(state.Driver, original.DriverId);
        Assert.Equal(7, original.Id.Version);
        string url = created.Headers.Location!.ToString();

        using var anonymous = await SendAsync(server, HttpMethod.Get, url, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var shipper = await SendAsync(server, HttpMethod.Get, url, state.Shipper);
        Assert.Equal(HttpStatusCode.Forbidden, shipper.StatusCode);
        using var other = await SendAsync(server, HttpMethod.Patch, url, state.OtherDriver, "{}", version: "1");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using var guessed = await SendAsync(server, HttpMethod.Get, url, state.OtherDriver);
        Assert.Equal(HttpStatusCode.NotFound, guessed.StatusCode);
        using var emptyPage = await SendAsync(server, HttpMethod.Get, Vehicles + "/mine", state.OtherDriver);
        Assert.Empty((await emptyPage.Content.ReadFromJsonAsync<FleetVehiclePage>(WireJson.Options))!.Items);
        using var second = await SendAsync(server, HttpMethod.Post, Vehicles, state.Driver, Spec, "second");
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        using var firstPage = await SendAsync(server, HttpMethod.Get, Vehicles + "/mine?limit=1", state.Driver);
        var page = (await firstPage.Content.ReadFromJsonAsync<FleetVehiclePage>(WireJson.Options))!;
        Assert.Equal(original.Id, Assert.Single(page.Items).Id);
        Assert.NotNull(page.NextCursor);
        using var secondPage = await SendAsync(server, HttpMethod.Get,
            Vehicles + "/mine?limit=1&cursor=" + page.NextCursor, state.Driver);
        var tail = (await secondPage.Content.ReadFromJsonAsync<FleetVehiclePage>(WireJson.Options))!;
        Assert.Equal((await SnapshotAsync(second)).Id, Assert.Single(tail.Items).Id);
        Assert.Null(tail.NextCursor);

        using var detail = await SendAsync(server, HttpMethod.Get, url, state.Driver);
        Assert.False((await detail.Content.ReadFromJsonAsync<VehicleDetails>(WireJson.Options))!.Eligible);
        state.EligibleVehicle = original.Id;
        using var eligible = await SendAsync(server, HttpMethod.Get, url, state.Driver);
        Assert.True((await eligible.Content.ReadFromJsonAsync<VehicleDetails>(WireJson.Options))!.Eligible);

        using var missing = await SendAsync(server, HttpMethod.Patch, url, state.Driver, "{}");
        Assert.Equal((HttpStatusCode)428, missing.StatusCode);
        using var invalid = await SendAsync(server, HttpMethod.Patch, url, state.Driver,
            """{"maxPayloadKg":"1000.0001"}""", version: "1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var badGeometry = await SendAsync(server, HttpMethod.Patch, url, state.Driver,
            """{"door":{"leftMm":2147483647,"bottomMm":0,"widthMm":100,"heightMm":100}}""", version: "1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badGeometry.StatusCode);
        using var foreignField = await SendAsync(server, HttpMethod.Patch, url, state.Driver,
            """{"active":false}""", version: "1");
        Assert.Equal(HttpStatusCode.BadRequest, foreignField.StatusCode);
        using var revised = await SendAsync(server, HttpMethod.Patch, url, state.Driver,
            """{"maxPayloadKg":"950","supports":[]}""", version: "1");
        var revisedVehicle = await SnapshotAsync(revised);
        Assert.Equal(2, revisedVehicle.Version);
        Assert.Empty(revisedVehicle.Supports);
        Assert.Equal("Box", revisedVehicle.BodyKind);
        using var stale = await SendAsync(server, HttpMethod.Patch, url, state.Driver, "{}", version: "1");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        using var replayed = await SendAsync(server, HttpMethod.Post, Vehicles, state.Driver, Spec, "create");
        Assert.Equal(created.Headers.Location, replayed.Headers.Location);
        using var tooPrecise = await SendAsync(server, HttpMethod.Post, Vehicles, state.Driver,
            Spec.Replace("1000.000", "1000.0000", StringComparison.Ordinal), "create");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooPrecise.StatusCode);
        Assert.Equal(1, (await SnapshotAsync(replayed)).Version);
        using var changedRequest = await SendAsync(server, HttpMethod.Post, Vehicles, state.Driver,
            Spec.Replace("Box", "Van", StringComparison.Ordinal), "create");
        Assert.Equal(HttpStatusCode.Conflict, changedRequest.StatusCode);

        state.CommittedVehicle = original.Id;
        using var blocked = await SendAsync(server, HttpMethod.Patch, url, state.Driver,
            """{"maxPayloadKg":"940"}""", version: "2");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        using var blockedDeactivate = await SendAsync(server, HttpMethod.Post, url + "/deactivate", state.Driver,
            key: "deactivate", version: "2");
        Assert.Equal(HttpStatusCode.Conflict, blockedDeactivate.StatusCode);
        state.CommittedVehicle = null;
        using var deactivated = await SendAsync(server, HttpMethod.Post, url + "/deactivate", state.Driver,
            key: "deactivate", version: "2");
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
        var inactive = await SnapshotAsync(deactivated);
        Assert.False(inactive.Active);
        Assert.Equal(3, inactive.Version);
        using var deactivateReplay = await SendAsync(server, HttpMethod.Post, url + "/deactivate", state.Driver,
            key: "deactivate", version: "2");
        Assert.Equal(deactivated.Headers.ETag, deactivateReplay.Headers.ETag);
        Assert.Equal(new long[] { 1, 2, 3 }, state.Events.Where(e => e.AggregateId == original.Id)
            .Select(e => e.AggregateVersion));
    }

    [FleetPostgresFact]
    public async Task LocksSerializeWithRevisionAndOutboxFailureRollsBack()
    {
        await using var server = await StartAsync();
        using var created = await SendAsync(server, HttpMethod.Post, Vehicles, server.State.Driver, Spec, "race");
        var original = await SnapshotAsync(created);
        string url = created.Headers.Location!.ToString();
        await using var readerScope = server.App.Services.CreateAsyncScope();
        var store = readerScope.ServiceProvider.GetRequiredService<IVehicleReadService>();
        var context = readerScope.ServiceProvider.GetRequiredService<FleetTestScope>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetAsync(original.Id, ReadMode.ForUpdate, default));
        await using var connection = await server.App.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        context.CurrentTransaction = transaction;
        var locked = await store.GetAsync(original.Id, ReadMode.ForUpdate, default);
        Assert.Equal(1, locked!.Version);

        server.State.LockReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = SendAsync(server, HttpMethod.Patch, url, server.State.Driver,
            """{"maxPayloadKg":"900"}""", version: "1");
        await server.State.LockReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using CancellationTokenSource lockTimeout = new(TimeSpan.FromSeconds(10));
        await using var waitingQuery = server.App.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_stat_activity
                WHERE wait_event_type = 'Lock' AND query LIKE '%FROM fleet.vehicles%'
                    AND query LIKE '%FOR UPDATE%'
            )
            """);
        while ((bool)(await waitingQuery.ExecuteScalarAsync(lockTimeout.Token))! == false)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), lockTimeout.Token);
        }

        Assert.False(waiting.IsCompleted);
        server.State.CommittedVehicle = original.Id;
        await transaction.CommitAsync();
        using var denied = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        server.State.CommittedVehicle = null;

        server.State.FailOutbox = true;
        await using var commandScope = server.App.Services.CreateAsyncScope();
        var commands = new VehicleCommands(new FleetTestActor(server.State.Driver),
            commandScope.ServiceProvider.GetRequiredService<FleetTestReaders>(),
            commandScope.ServiceProvider.GetRequiredService<IVehicleStore>(),
            commandScope.ServiceProvider.GetRequiredService<FleetTestReaders>(),
            commandScope.ServiceProvider.GetRequiredService<FleetTestScope>(), TimeProvider.System);
        await Assert.ThrowsAsync<InvalidOperationException>(() => commands.HandleAsync(new ReviseVehicle(original.Id,
            _ => null, spec => Result<VehicleSpecification>.Success(spec with { MaxPayloadKg = 800 })), default));
        context.CurrentTransaction = null;
        Assert.Equal(1, (await store.GetAsync(original.Id, ReadMode.Snapshot, default))!.Version);
        Assert.Single(server.State.Events);

        server.State.FailOutbox = false;
        var revisions = await Task.WhenAll(
            SendAsync(server, HttpMethod.Patch, url, server.State.Driver, """{"maxPayloadKg":"900"}""", version: "1"),
            SendAsync(server, HttpMethod.Patch, url, server.State.Driver, """{"maxPayloadKg":"850"}""", version: "1"));
        using var updated = Assert.Single(revisions, result => result.StatusCode == HttpStatusCode.OK);
        using var stale = Assert.Single(revisions, result => result.StatusCode == HttpStatusCode.PreconditionFailed);
        Assert.Equal(2, (await SnapshotAsync(updated)).Version);
        await using var nextTransaction = await connection.BeginTransactionAsync();
        context.CurrentTransaction = nextTransaction;
        Assert.Equal(2, (await store.GetAsync(original.Id, ReadMode.ForUpdate, default))!.Version);
        await nextTransaction.RollbackAsync();

        await using var invalidWrite = server.App.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "UPDATE fleet.vehicles SET spec_version = 0 WHERE id = $1");
        invalidWrite.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = original.Id });
        var constraintError = await Assert.ThrowsAsync<PostgresException>(() => invalidWrite.ExecuteNonQueryAsync());
        Assert.Equal("ck_vehicles_spec_version", constraintError.ConstraintName);
    }

    private static async Task<HttpResponseMessage> SendAsync(TestServer server, HttpMethod method, string url,
        Guid? actor, string? json = null, string? key = null, string? version = null)
    {
        using HttpRequestMessage request = new(method, url);
        if (actor is { } id)
        {
            request.Headers.Add("X-Test-Actor", id.ToString());
        }

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (version is not null)
        {
            request.Headers.Add("If-Match", $"\"{version}\"");
        }

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await server.Client.SendAsync(request);
    }

    private static async Task<VehicleSpecSnapshot> SnapshotAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<VehicleSpecSnapshot>(WireJson.Options))!;
    }

    private static async Task<TestServer> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddOpenApi(options => options.DescribeFleet("Bearer"));
        builder.Services.AddHttpContextAccessor();
        var state = new FleetTestState();
        builder.Services.AddSingleton(state);
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
            Environment.GetEnvironmentVariable("WAYCARGO_FLEET_TEST_POSTGRES")!));
        builder.Services.AddScoped<FleetTestScope>();
        builder.Services.AddScoped<IFleetCommandScope>(sp => sp.GetRequiredService<FleetTestScope>());
        builder.Services.AddScoped<IFleetPostgresScope>(sp => sp.GetRequiredService<FleetTestScope>());
        builder.Services.AddScoped<FleetTestReaders>();
        builder.Services.AddScoped<Identity.Contracts.V1.IActorReader>(sp => sp.GetRequiredService<FleetTestReaders>());
        builder.Services.AddScoped<Trips.Contracts.V1.ITripSnapshotReader>(sp => sp.GetRequiredService<FleetTestReaders>());
        builder.Services.AddScoped<Documents.Contracts.V1.IDocumentReader>(sp => sp.GetRequiredService<FleetTestReaders>());
        builder.Services.AddScoped<Identity.Contracts.V1.ICurrentActor>(sp =>
            new FleetTestActor(Guid.TryParse(sp.GetRequiredService<IHttpContextAccessor>().HttpContext?
                .User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null));
        builder.Services.AddFleet();
        var app = builder.Build();
        app.MapFleet();
        app.MapOpenApi();
        var factory = app.Services.GetRequiredService<IDbContextFactory<FleetDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await app.StartAsync();
        return new(app, new HttpClient { BaseAddress = new(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(20) }, state);
    }

    private sealed record TestServer(WebApplication App, HttpClient Client, FleetTestState State) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers["X-Test-Actor"], out var actor))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, actor.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
