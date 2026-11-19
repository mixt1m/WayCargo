using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Cargo.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.TestKit;

namespace WayCargo.Cargo.Tests;

public sealed class CargoDatabase : IAsyncLifetime
{
    public TestDatabase Database { get; } = new();

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        if (Database.Available)
        {
            await Database.MigrateAsync(source => new CargoDbContext(
                TestDatabase.Configure<CargoDbContext>(source, CargoDbContext.Configure)));
        }
    }

    public Task DisposeAsync() => Database.DisposeAsync();
}

// Identity stand-ins: the header names the authenticated user, the dictionary holds authoritative state.
internal sealed class Actors : IActorReader
{
    public ConcurrentDictionary<Guid, ActorSnapshot> Users { get; } = new();

    public Guid Add(params BusinessRole[] roles)
    {
        var id = Guid.CreateVersion7();
        Users[id] = new(id, 1, true, true, [.. roles]);
        return id;
    }

    public Task<ActorSnapshot?> GetAsync(Guid userId, ReadMode mode, CancellationToken ct) =>
        Task.FromResult(Users.GetValueOrDefault(userId));
}

internal sealed class HeaderActor(IHttpContextAccessor http) : ICurrentActor
{
    public Guid? UserId => Guid.TryParse(http.HttpContext?.User.FindFirstValue("sub"), out var id) ? id : null;
}

internal sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(Request.Headers.TryGetValue("X-Test-User", out var user)
            ? AuthenticateResult.Success(new(new(new ClaimsIdentity([new Claim("sub", user.ToString())], Name)),
                Name))
            : AuthenticateResult.NoResult());
}

internal sealed record Invalidation(Guid CargoId, long Version, string Reason);

internal sealed class Invalidations : IApplicationInvalidationPort
{
    public ConcurrentQueue<Invalidation> Calls { get; } = new();

    public Task InvalidateForCargoAsync(Guid cargoId, long newCargoVersion, string reason, CancellationToken ct)
    {
        Calls.Enqueue(new(cargoId, newCargoVersion, reason));
        return Task.CompletedTask;
    }
}

internal sealed class CargoHost : IAsyncDisposable
{
    private CargoHost(WebApplication app, Actors actors, Invalidations invalidations)
    {
        App = app;
        Actors = actors;
        Invalidations = invalidations;
        Client = new HttpClient { BaseAddress = new(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) };
    }

    public WebApplication App { get; }
    public Actors Actors { get; }
    public Invalidations Invalidations { get; }
    public HttpClient Client { get; }

    public static async Task<CargoHost> StartAsync(TestDatabase database)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var actors = new Actors();
        var invalidations = new Invalidations();
        builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(database.ConnectionString));
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IActorReader>(actors);
        builder.Services.AddScoped<ICurrentActor, HeaderActor>();
        builder.Services.AddSingleton<IApplicationInvalidationPort>(invalidations);
        builder.Services.AddAuthentication(TestAuthentication.Name)
            .AddScheme<AuthenticationSchemeOptions, TestAuthentication>(TestAuthentication.Name, null);
        builder.Services.AddAuthorization();
        builder.Services.AddCargoModule(builder.Configuration);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCargo();
        await app.StartAsync();
        return new(app, actors, invalidations);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Guid? user, object? body = null,
        string? key = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body, WireJson.Options),
                Encoding.UTF8, "application/json");
        }

        if (user is { } id)
        {
            request.Headers.Add("X-Test-User", id.ToString());
        }

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await Client.SendAsync(request);
    }

    public async Task<JsonElement> CreateAsync(Guid owner, CargoForm? form = null)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/v1/cargo", owner, form ?? Forms.Boxes(),
            Guid.NewGuid().ToString());
        return await Json.ReadAsync(response, System.Net.HttpStatusCode.Created);
    }

    public async Task<JsonElement> PublishAsync(Guid owner, JsonElement cargo, object? body = null)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/api/v1/cargo/{Json.Id(cargo)}/publish", owner, body,
            Guid.NewGuid().ToString(), Json.ETag(cargo));
        return await Json.ReadAsync(response, System.Net.HttpStatusCode.OK);
    }

    public async Task<T> InTransactionAsync<T>(Func<IServiceProvider, CancellationToken, Task<T>> work)
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BuildingBlocks.Persistence.Postgres.PostgresUnitOfWork>()
            .ExecuteAsync(ct => work(scope.ServiceProvider, ct), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }
}

internal static class Json
{
    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response, System.Net.HttpStatusCode status)
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    public static async Task ProblemAsync(HttpResponseMessage response, System.Net.HttpStatusCode status, string code,
        string? field = null)
    {
        var problem = await ReadAsync(response, status);
        Assert.Equal(code, problem.GetProperty("code").GetString());
        if (field is not null)
        {
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.ToString());
        }
    }

    public static Guid Id(JsonElement cargo) => cargo.GetProperty("id").GetGuid();

    public static string ETag(JsonElement cargo) => $"\"{cargo.GetProperty("version").GetString()}\"";

    public static string Text(JsonElement element, string name) => element.GetProperty(name).GetString()!;
}

internal static class Forms
{
    public static readonly DateTimeOffset Tomorrow = new(DateTime.UtcNow.Date.AddDays(2), TimeSpan.Zero);

    public static CargoVisit Visit(double latitude, double longitude, string address, string locality,
        DateTimeOffset start) => new(new(new(latitude, longitude), address, "Europe/Moscow"), locality,
        new(start, start.AddHours(4)), 1800);

    public static CargoGroupForm Box(int quantity = 4, Guid? id = null, string mass = "250") => new(quantity,
        CargoGroup.Cuboid, decimal.Parse(mass, System.Globalization.CultureInfo.InvariantCulture),
        [Orientation.XYZ, Orientation.YXZ], true, true, true, [], [], id, new SizeMm(1200, 800, 900));

    public static CargoForm Boxes(params CargoGroupForm[] groups) => new("Паллеты с посудой",
        Visit(55.7512, 37.6184, "Москва, Красная площадь, 1", "Москва", Tomorrow),
        Visit(59.9386, 30.3141, "Санкт-Петербург, Дворцовая площадь, 2", "Санкт-Петербург", Tomorrow.AddDays(1)),
        groups.Length == 0 ? [Box()] : [.. groups], new(18000m, "RUB"), "Хрупкое, не кантовать");
}
