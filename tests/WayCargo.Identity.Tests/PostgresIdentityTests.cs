using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.TestKit;

namespace WayCargo.Identity.Tests;

public sealed class PostgresIdentityTests(IdentityDatabase fixture) : IClassFixture<IdentityDatabase>
{
    private TestDatabase Database => fixture.Database;

    [PostgresFact]
    public async Task RegistrationWithBothRolesRequiresConfirmedEmailBeforeLogin()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        string email = Email();
        using var registered = await host.PostAsync("/api/v1/auth/register",
            $$"""{"email":"{{email}}","password":"correct-horse-42","displayName":"Анна","roles":["Shipper","Driver"]}""");
        Assert.Equal(HttpStatusCode.Accepted, registered.StatusCode);

        using var early = await host.PostAsync("/api/v1/auth/login", Login(email, "correct-horse-42"));
        await AssertProblemAsync(early, HttpStatusCode.Forbidden, ErrorCodes.EmailNotConfirmed);

        var mail = host.Mailbox.Last(email, IdentityMailKind.ConfirmEmail);
        using var badToken = await host.PostAsync("/api/v1/auth/verify-email",
            JsonSerializer.Serialize(new { userId = mail.UserId, token = "forged" }));
        await AssertProblemAsync(badToken, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput);
        using var verified = await host.PostAsync("/api/v1/auth/verify-email",
            JsonSerializer.Serialize(new { userId = mail.UserId, token = mail.Token }));
        Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);

        var session = await host.LoginAsync(email, "correct-horse-42");
        Assert.Equal(["Shipper", "Driver"], session.Profile.GetProperty("roles").EnumerateArray().Select(role => role.GetString()));
        Assert.Equal("2", session.Profile.GetProperty("version").GetString());
        Assert.False(session.Profile.TryGetProperty("refreshToken", out _));

        using var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/users/me");
        session.Authorize(me);
        using var profile = await host.Client.SendAsync(me);
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        Assert.Equal("\"2\"", profile.Headers.ETag?.Tag);
        Assert.Equal("no-store", profile.Headers.CacheControl?.ToString());

        var actor = await ReadActorAsync(host, session.UserId, ReadMode.Snapshot);
        Assert.Equal(new[] { BusinessRole.Shipper, BusinessRole.Driver }.Order(), actor!.Roles);
        Assert.True(actor.Enabled && actor.EmailConfirmed);
    }

    [PostgresFact]
    public async Task RegistrationDoesNotRevealExistingAccountsAndValidatesInput()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        string email = Email();
        await host.SignUpAsync(email);

        using var again = await host.PostAsync("/api/v1/auth/register",
            $$"""{"email":"{{email}}","password":"another-pass-77","displayName":"Кто-то","roles":["Shipper"]}""");
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Null(host.Mailbox.Last(email, IdentityMailKind.AlreadyRegistered).Token);

        using var admin = await host.PostAsync("/api/v1/auth/register",
            $$"""{"email":"{{Email()}}","password":"correct-horse-42","displayName":"X","roles":["Administrator"]}""");
        await AssertProblemAsync(admin, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "roles");
        using var weak = await host.PostAsync("/api/v1/auth/register",
            $$"""{"email":"{{Email()}}","password":"short","displayName":"X","roles":["Driver"]}""");
        await AssertProblemAsync(weak, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "password");
        using var text = await host.PostAsync("/api/v1/auth/register", null, request =>
            request.Content = new StringContent("email=x", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        using var malformed = await host.PostAsync("/api/v1/auth/register", """{"email":1}""");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [PostgresFact]
    public async Task RefreshRotatesAndReuseRevokesTheWholeFamily()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        var first = await host.SignUpAsync(Email());

        using var rotated = await host.PostAsync("/api/v1/auth/refresh", null, request => first.CookieRequest(request));
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var second = await BrowserSession.FromAsync(rotated);
        Assert.NotEqual(first.RefreshCookie, second.RefreshCookie);

        // The stolen first token is replayed: both it and the legitimate successor stop working.
        using var replay = await host.PostAsync("/api/v1/auth/refresh", null, request => first.CookieRequest(request));
        await AssertProblemAsync(replay, HttpStatusCode.Unauthorized, ErrorCodes.Unauthorized);
        using var successor = await host.PostAsync("/api/v1/auth/refresh", null, request => second.CookieRequest(request));
        Assert.Equal(HttpStatusCode.Unauthorized, successor.StatusCode);
        Assert.Equal(2L, await Database.ScalarAsync<long>("""
            SELECT count(*) FROM identity.refresh_sessions WHERE user_id = $1 AND revoked_reason = 'reuse'
            """, first.UserId));
    }

    [PostgresFact]
    public async Task CookieOperationsRequireCsrfTokenAndAllowedOrigin()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        var session = await host.SignUpAsync(Email());

        using var noHeader = await host.PostAsync("/api/v1/auth/refresh", null,
            request => session.CookieRequest(request, csrf: false));
        Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        using var foreign = await host.PostAsync("/api/v1/auth/refresh", null,
            request => session.CookieRequest(request, origin: "https://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using var crossLogin = await host.PostAsync("/api/v1/auth/login", Login(Email(), "x"),
            request => request.Headers.Add("Origin", "https://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, crossLogin.StatusCode);

        using var logout = await host.PostAsync("/api/v1/auth/logout", null, request => session.CookieRequest(request));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var afterLogout = await host.PostAsync("/api/v1/auth/refresh", null, request => session.CookieRequest(request));
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    [PostgresFact]
    public async Task AdministratorNeedsTheAuthenticatorCode()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        string email = Email();
        await using var scope = host.App.Services.CreateAsyncScope();
        var provisioned = await scope.ServiceProvider.GetRequiredService<AccountAdministration>()
            .ProvisionAdministratorAsync(email, "admin-secret-2026", "Администратор", CancellationToken.None);
        Assert.True(provisioned.IsSuccess);
        Assert.StartsWith("otpauth://totp/WayCargo:", provisioned.Value.AuthenticatorUri, StringComparison.Ordinal);

        using var noCode = await host.PostAsync("/api/v1/auth/login", Login(email, "admin-secret-2026"));
        await AssertProblemAsync(noCode, HttpStatusCode.Unauthorized, ErrorCodes.MfaRequired);
        using var wrongCode = await host.PostAsync("/api/v1/auth/login",
            JsonSerializer.Serialize(new { email, password = "admin-secret-2026", mfaCode = "000000" }));
        await AssertProblemAsync(wrongCode, HttpStatusCode.Unauthorized, ErrorCodes.InvalidCredentials);

        var admin = await host.LoginAsync(email, "admin-secret-2026",
            Totp.Code(provisioned.Value.AuthenticatorKey, DateTimeOffset.UtcNow));
        Assert.True(admin.Profile.GetProperty("mfaEnabled").GetBoolean());
        Assert.Equal(["Administrator"], admin.Profile.GetProperty("roles").EnumerateArray().Select(role => role.GetString()));

        // An administrator cannot turn the account into a self-service one.
        using var patch = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/users/me")
        {
            Content = new StringContent("""{"roles":["Shipper"]}""", Encoding.UTF8, "application/json")
        };
        admin.Authorize(patch);
        patch.Headers.TryAddWithoutValidation("If-Match", admin.Profile.GetProperty("version").GetString() is { } v ? $"\"{v}\"" : null);
        using var denied = await host.Client.SendAsync(patch);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [PostgresFact]
    public async Task SuspensionRevokesSessionsLocksTheActorAndPublishesTheEvent()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        string email = Email();
        var session = await host.SignUpAsync(email);
        var correlation = Guid.CreateVersion7();

        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            var suspended = await scope.ServiceProvider.GetRequiredService<AccountAdministration>()
                .SuspendAsync(session.UserId, "Нарушение правил демо", correlation, CancellationToken.None);
            Assert.True(suspended.IsSuccess);
            Assert.False(suspended.Value.Enabled);
        }

        Assert.Equal(1L, await Database.ScalarAsync<long>("""
            SELECT count(*) FROM platform.outbox WHERE routing_key = 'user.suspended.v1' AND aggregate_id = $1
              AND correlation_id = $2 AND body LIKE '%"payload":{"userId":"' || $1::text || '"}%'
            """, session.UserId, correlation));

        using var refresh = await host.PostAsync("/api/v1/auth/refresh", null, request => session.CookieRequest(request));
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        using var login = await host.PostAsync("/api/v1/auth/login", Login(email, "correct-horse-42"));
        await AssertProblemAsync(login, HttpStatusCode.Forbidden, ErrorCodes.AccountSuspended);

        // A still-valid access token reaches the API, but authoritative state denies the actor.
        using var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/users/me");
        session.Authorize(me);
        using var profile = await host.Client.SendAsync(me);
        await AssertProblemAsync(profile, HttpStatusCode.Forbidden, ErrorCodes.AccountSuspended);

        var locked = await ReadActorAsync(host, session.UserId, ReadMode.ForUpdate);
        Assert.False(locked!.Enabled);
    }

    [PostgresFact]
    public async Task ActorReaderForUpdateSerializesConcurrentCommands()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        var session = await host.SignUpAsync(Email());
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var first = host.App.Services.CreateAsyncScope();
        await using var second = host.App.Services.CreateAsyncScope();
        var holder = Run(first, async (reader, ct) =>
        {
            await reader.GetAsync(session.UserId, ReadMode.ForUpdate, ct);
            held.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return true;
        });
        await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waiter = Run(second, async (reader, ct) =>
            (await reader.GetAsync(session.UserId, ReadMode.ForUpdate, ct)) is not null);
        await Task.Delay(200);
        Assert.False(waiter.IsCompleted);
        release.SetResult();
        Assert.True(await holder);
        Assert.True(await waiter.WaitAsync(TimeSpan.FromSeconds(30)));

        await using var outside = host.App.Services.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() => outside.ServiceProvider.GetRequiredService<IActorReader>()
            .GetAsync(session.UserId, ReadMode.ForUpdate, CancellationToken.None));
        Assert.Null(await outside.ServiceProvider.GetRequiredService<IActorReader>()
            .GetAsync(Guid.CreateVersion7(), ReadMode.Snapshot, CancellationToken.None));

        var contacts = outside.ServiceProvider.GetRequiredService<IContactReader>();
        var contact = await contacts.GetAsync(session.UserId, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(contact!.DisplayName));
        Assert.Null(contact.Phone);
        Assert.NotNull(contact.Email);
        await Database.ScalarAsync<object>(
            "UPDATE identity.users SET phone_number = '+7 900 000-00-00' WHERE id = $1", session.UserId);
        Assert.Equal(contact with { Phone = "+7 900 000-00-00" }, await contacts.GetAsync(session.UserId, CancellationToken.None));
        Assert.Null(await contacts.GetAsync(Guid.CreateVersion7(), CancellationToken.None));
        var profiles = outside.ServiceProvider.GetRequiredService<IPublicProfileReader>();
        var profile = await profiles.GetAsync(session.UserId, CancellationToken.None);
        var publicField = Assert.Single(JsonSerializer.SerializeToElement(profile).EnumerateObject());
        Assert.Equal(nameof(PublicUserProfile.DisplayName), publicField.Name);
        Assert.Equal(contact.DisplayName, publicField.Value.GetString());
        Assert.Null(await profiles.GetAsync(Guid.CreateVersion7(), CancellationToken.None));

        static Task<bool> Run(AsyncServiceScope scope, Func<IActorReader, CancellationToken, Task<bool>> work) =>
            scope.ServiceProvider.GetRequiredService<PostgresUnitOfWork>().ExecuteAsync(ct =>
                work(scope.ServiceProvider.GetRequiredService<IActorReader>(), ct), CancellationToken.None);
    }

    [PostgresFact]
    public async Task PasswordResetChangesThePasswordAndEndsEverySession()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        string email = Email();
        var session = await host.SignUpAsync(email);

        using var unknown = await host.PostAsync("/api/v1/auth/password-reset/request",
            JsonSerializer.Serialize(new { email = Email() }));
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        using var requested = await host.PostAsync("/api/v1/auth/password-reset/request",
            JsonSerializer.Serialize(new { email }));
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var mail = host.Mailbox.Last(email, IdentityMailKind.ResetPassword);

        using var confirmed = await host.PostAsync("/api/v1/auth/password-reset/confirm",
            JsonSerializer.Serialize(new { userId = mail.UserId, token = mail.Token, newPassword = "brand-new-pass-9" }));
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        using var reused = await host.PostAsync("/api/v1/auth/password-reset/confirm",
            JsonSerializer.Serialize(new { userId = mail.UserId, token = mail.Token, newPassword = "another-pass-99" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);

        using var refresh = await host.PostAsync("/api/v1/auth/refresh", null, request => session.CookieRequest(request));
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        using var oldPassword = await host.PostAsync("/api/v1/auth/login", Login(email, "correct-horse-42"));
        await AssertProblemAsync(oldPassword, HttpStatusCode.Unauthorized, ErrorCodes.InvalidCredentials);
        await host.LoginAsync(email, "brand-new-pass-9");
    }

    [PostgresFact]
    public async Task ProfileUpdateRequiresTheCurrentVersion()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        var session = await host.SignUpAsync(Email(), roles: "\"Shipper\"");

        using var missing = await PatchAsync(host, session, """{"displayName":"Борис"}""", null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        using var stale = await PatchAsync(host, session, """{"displayName":"Борис"}""", "\"1\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var unknown = await PatchAsync(host, session, """{"email":"x@y.z"}""", "\"2\"");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var invalid = await PatchAsync(host, session, """{"roles":[]}""", "\"2\"");
        await AssertProblemAsync(invalid, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "roles");

        using var updated = await PatchAsync(host, session,
            """{"displayName":"Борис","phone":"+7 900 000-00-00","roles":["Driver","Shipper"]}""", "\"2\"");
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("\"3\"", updated.Headers.ETag?.Tag);
        using var json = JsonDocument.Parse(await updated.Content.ReadAsStringAsync());
        Assert.Equal("Борис", json.RootElement.GetProperty("displayName").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("roles").GetArrayLength());

        using var cleared = await PatchAsync(host, session, """{"phone":null}""", "\"3\"");
        using var clearedJson = JsonDocument.Parse(await cleared.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, clearedJson.RootElement.GetProperty("phone").ValueKind);

        using var anonymous = await host.Client.GetAsync("/api/v1/users/me");
        await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, ErrorCodes.Unauthorized);
    }

    [PostgresFact]
    public async Task RepeatedWrongPasswordsLockTheAccount()
    {
        await using var host = await IdentityHost.StartAsync(Database);
        string email = Email();
        await host.SignUpAsync(email);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using var wrong = await host.PostAsync("/api/v1/auth/login", Login(email, "wrong-password-1"));
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var locked = await host.PostAsync("/api/v1/auth/login", Login(email, "correct-horse-42"));
        await AssertProblemAsync(locked, HttpStatusCode.TooManyRequests, ErrorCodes.QuotaExceeded);
    }

    [PostgresFact]
    public async Task LoginIsRateLimitedPerClient()
    {
        await using var host = await IdentityHost.StartAsync(Database, loginPermits: 2);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var allowed = await host.PostAsync("/api/v1/auth/login", Login(Email(), "x"));
            Assert.Equal(HttpStatusCode.Unauthorized, allowed.StatusCode);
        }

        using var limited = await host.PostAsync("/api/v1/auth/login", Login(Email(), "x"));
        await AssertProblemAsync(limited, HttpStatusCode.TooManyRequests, ErrorCodes.QuotaExceeded);
        Assert.NotNull(limited.Headers.RetryAfter);

        // Restoring a session has its own budget: it still answers when login attempts are spent.
        using var refresh = await host.PostAsync("/api/v1/auth/refresh", null);
        Assert.Equal(HttpStatusCode.Forbidden, refresh.StatusCode);
    }

    private static async Task<HttpResponseMessage> PatchAsync(IdentityHost host, BrowserSession session, string json,
        string? ifMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/users/me")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        session.Authorize(request);
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await host.Client.SendAsync(request);
    }

    private static async Task<ActorSnapshot?> ReadActorAsync(IdentityHost host, Guid userId, ReadMode mode)
    {
        await using var scope = host.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PostgresUnitOfWork>().ExecuteAsync(ct =>
            scope.ServiceProvider.GetRequiredService<IActorReader>().GetAsync(userId, mode, ct), CancellationToken.None);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code,
        string? field = null)
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
        if (field is not null)
        {
            Assert.True(json.RootElement.GetProperty("errors").TryGetProperty(field, out _), body);
        }
    }

    private static string Login(string email, string password) => JsonSerializer.Serialize(new { email, password });

    private static string Email() => $"user-{Guid.NewGuid():N}@waycargo.test";
}
