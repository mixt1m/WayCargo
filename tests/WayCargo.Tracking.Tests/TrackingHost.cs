using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Tracking.Application;
using WayCargo.Tracking.Infrastructure;
using WayCargo.Tracking.Presentation;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Tracking.Tests;

public sealed class TrackingPostgresFactAttribute : FactAttribute
{
    public TrackingPostgresFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("WAYCARGO_TRACKING_TEST_POSTGRES") is null)
        {
            Skip = "Set WAYCARGO_TRACKING_TEST_POSTGRES to a dedicated PostGIS database.";
        }
    }
}

internal sealed class TrackingHost : IAsyncDisposable
{
    public NpgsqlDataSource Database { get; }
    public WebApplication App { get; }
    public HttpClient Client { get; }
    public TestPorts Ports { get; }
    public TestClock Clock { get; }
    public Uri BaseAddress => Client.BaseAddress!;
    public IGpsStore Store => App.Services.GetRequiredService<IGpsStore>();

    private TrackingHost(NpgsqlDataSource database, WebApplication app, TestPorts ports, TestClock clock)
    {
        Database = database;
        App = app;
        Ports = ports;
        Clock = clock;
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        Client = new HttpClient { BaseAddress = new Uri(addresses.Addresses.Single()) };
    }

    public static async Task<TrackingHost> StartAsync(TrackingOptions? options = null, bool cleanup = false)
    {
        var database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("WAYCARGO_TRACKING_TEST_POSTGRES")!);
        var clock = new TestClock();
        var ports = new TestPorts(clock);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(database);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<IActorReader>(ports);
        builder.Services.AddSingleton<ITripSnapshotReader>(ports);
        builder.Services.AddSingleton<IOrderReadService>(ports);
        builder.Services.AddSingleton<ITrackingAccessPolicy>(ports);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentActor, CurrentActor>();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(json => WireJson.Configure(json.SerializerOptions));
        builder.Services.AddTrackingStorage(options ?? new() { SubscriptionPollSeconds = 1 }).AddTrackingEndpoints();
        if (cleanup)
        {
            builder.Services.AddTrackingCleanup();
        }
        builder.Services.AddOpenApi(openApi =>
        {
            openApi.AddDocumentTransformer((document, _, _) =>
            {
                document.Components ??= new();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["Bearer"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer" }
                };
                return Task.CompletedTask;
            });
            openApi.DescribeTracking("Bearer");
        });
        var app = builder.Build();
        app.MapTracking();
        app.MapOpenApi();
        await using (var context = await app.Services.GetRequiredService<IDbContextFactory<TrackingDbContext>>()
            .CreateDbContextAsync())
        {
            await context.Database.MigrateAsync();
        }
        await app.StartAsync();
        return new(database, app, ports, clock);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Guid? actor,
        HttpContent? content = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (actor is { } id)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Test", id.ToString());
        }
        return await Client.SendAsync(request, ct);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
        await Database.DisposeAsync();
    }

    private sealed class CurrentActor(IHttpContextAccessor context) : ICurrentActor
    {
        public Guid? UserId => Guid.TryParse(context.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier),
            out var id) ? id : null;
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Test ", StringComparison.Ordinal) || !Guid.TryParse(header[5..], out var user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new(identity), Scheme.Name)));
        }
    }
}

internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = GpsValidationTests.Now;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class TestPorts(TestClock clock) : IActorReader, ITripSnapshotReader, IOrderReadService, ITrackingAccessPolicy
{
    public Guid TripId { get; } = Guid.NewGuid();
    public Guid OrderId { get; } = Guid.NewGuid();
    public Guid Driver { get; } = Guid.NewGuid();
    public Guid Shipper { get; } = Guid.NewGuid();
    public bool Active { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public bool OrderOpen { get; set; } = true;
    public bool PolicyUnavailable { get; set; }
    public TaskCompletionSource? PolicyPending { get; set; }
    public DateTimeOffset ConfirmedAt { get; set; } = GpsValidationTests.Now.AddMinutes(-2);
    public DateTimeOffset? VisibleUntil { get; set; }

    Task<ActorSnapshot?> IActorReader.GetAsync(Guid userId, ReadMode mode, CancellationToken ct) =>
        Task.FromResult<ActorSnapshot?>(new(userId, 1, Enabled, true,
            [userId == Shipper ? BusinessRole.Shipper : BusinessRole.Driver]));

    Task<TripSnapshot?> ITripSnapshotReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
        Task.FromResult<TripSnapshot?>(id == TripId
            ? new(TripId, 1, Driver, Guid.Empty, Active ? TripState.Active : TripState.Completed,
                new(0, 0), clock.Now, clock.Now, [], 0, 0, 0, new(null, null, null, null, null),
                null!, null, [], [])
            : null);

    public Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct) => Task.FromResult(false);

    Task<OrderAccessSnapshot?> IOrderReadService.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
        Task.FromResult<OrderAccessSnapshot?>(id == OrderId
            ? new(OrderId, 1, Guid.Empty, TripId, Guid.Empty, Driver, Shipper,
                OrderOpen ? OrderState.InTransit : OrderState.Closed, ConfirmedAt, null)
            : null);

    public async Task<Window?> GetVisibleWindowAsync(Guid orderId, Guid viewerId, CancellationToken ct)
    {
        if (PolicyPending is { } pending)
        {
            pending.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        if (PolicyUnavailable)
        {
            throw new ContractFailure(ErrorCodes.ProviderUnavailable);
        }
        return orderId == OrderId && (viewerId == Shipper || viewerId == Driver) &&
            Active && OrderOpen && Enabled ? new(ConfirmedAt, VisibleUntil ?? clock.Now) : null;
    }
}
