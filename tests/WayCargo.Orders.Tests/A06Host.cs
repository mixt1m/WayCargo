using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using WayCargo.Administration.Infrastructure;
using WayCargo.Administration.Presentation;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Infrastructure;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;
using WayCargo.Identity.Infrastructure;
using WayCargo.Identity.Presentation;
using WayCargo.Notifications.Infrastructure;
using WayCargo.Notifications.Presentation;
using WayCargo.Orders.Application;
using WayCargo.Orders.Presentation;
using WayCargo.Reviews.Infrastructure;
using WayCargo.Reviews.Presentation;
using WayCargo.TestKit;

namespace WayCargo.Orders.Tests;

public sealed class A06Database : IAsyncLifetime
{
    internal OrdersDatabase Orders { get; } = new();
    internal TestDatabase Database => Orders.Database;

    public async Task InitializeAsync()
    {
        await Orders.InitializeAsync();
        if (!Database.Available) return;
        await Database.MigrateAsync(source => new AdministrationDbContext(
            TestDatabase.Configure<AdministrationDbContext>(source, AdministrationDbContext.Configure)));
        await Database.MigrateAsync(source => new DocumentsDbContext(
            TestDatabase.Configure<DocumentsDbContext>(source, DocumentsDbContext.Configure)));
        await Database.MigrateAsync(source => new IdentityStoreContext(
            TestDatabase.Configure<IdentityStoreContext>(source, IdentityStoreContext.Configure)));
        await Database.MigrateAsync(source => new NotificationsDbContext(
            TestDatabase.Configure<NotificationsDbContext>(source, NotificationsDbContext.Configure)));
        await Database.MigrateAsync(source => new ReviewsDbContext(
            TestDatabase.Configure<ReviewsDbContext>(source, ReviewsDbContext.Configure)));
    }

    public Task DisposeAsync() => Orders.DisposeAsync();
}

internal sealed class A06Host(WebApplication app, HttpClient client) : IAsyncDisposable
{
    public const string Password = "synthetic-password-42";
    public IServiceProvider Services => app.Services;

    public static async Task<A06Host> StartAsync(Scenario scenario, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration["Identity:Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        scenario.Register(builder.Services, new OrdersSettings());
        builder.Services.RemoveAll<IActorReader>();
        builder.Services.RemoveAll<IContactReader>();
        builder.Services.RemoveAll<ICurrentActor>();
        builder.Services.RemoveAll<IDocumentReader>();
        builder.Services.AddIdentityModule(builder.Configuration);
        builder.Services.AddAdministrationModule().AddNotificationsModule().AddReviewsModule();
        builder.Services.AddDocumentsModule(builder.Configuration);
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddOpenApi(options => options.DescribeA06());
        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOrders().MapAdministration().MapNotifications().MapReviews().MapIdentityAdministration();
        app.MapOpenApi();
        await app.StartAsync();
        return new(app, new HttpClient { BaseAddress = new(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) });
    }

    public async Task<string> AddUserAsync(Guid id, params BusinessRole[] roles)
    {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<UserAccount>>();
        var email = id.ToString("N") + "@example.test";
        var user = UserAccount.Create(email, "Synthetic User", DateTimeOffset.UtcNow);
        user.Id = id;
        user.EmailConfirmed = true;
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        Assert.True((await users.AddToRolesAsync(user, roles.Select(role => role.ToString()))).Succeeded);
        var command = scope.ServiceProvider.GetRequiredService<AccountCommands>();
        var login = await command.HandleAsync(new SignIn(email, Password, null), default);
        Assert.True(login.IsSuccess);
        return login.Value.Access.Value;
    }

    public async Task<(Guid Id, string Token)> AddAdminAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var email = Guid.NewGuid().ToString("N") + "@example.test";
        var provisioned = await scope.ServiceProvider.GetRequiredService<AccountAdministration>()
            .ProvisionAdministratorAsync(email, Password, "Synthetic Admin", default);
        Assert.True(provisioned.IsSuccess);
        var command = scope.ServiceProvider.GetRequiredService<AccountCommands>();
        var passwordOnly = await command.HandleAsync(new SignIn(email, Password, null), default);
        Assert.False(passwordOnly.IsSuccess);
        Assert.Equal("MfaRequired", passwordOnly.Error.Code);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<UserAccount>>();
        var admin = await users.FindByEmailAsync(email);
        var code = Totp.Code(provisioned.Value.AuthenticatorKey, DateTimeOffset.UtcNow);
        var login = await command.HandleAsync(new SignIn(email, Password, code), default);
        Assert.True(login.IsSuccess);
        return (admin!.Id, login.Value.Access.Value);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token = null,
        object? body = null, string? key = null, long? version = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body, options: WireJson.Options);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        if (version is { } value) request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{value}\""));
        return await client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
