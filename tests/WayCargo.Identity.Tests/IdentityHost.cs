using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Npgsql;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Identity.Application;
using WayCargo.Identity.Infrastructure;
using WayCargo.Identity.Presentation;
using WayCargo.TestKit;

namespace WayCargo.Identity.Tests;

public sealed class IdentityDatabase : IAsyncLifetime
{
    public TestDatabase Database { get; } = new();

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        if (Database.Available)
        {
            await Database.MigrateAsync(source => new IdentityStoreContext(
                TestDatabase.Configure<IdentityStoreContext>(source, IdentityStoreContext.Configure)));
        }
    }

    public Task DisposeAsync() => Database.DisposeAsync();
}

internal sealed class Mailbox : IIdentityMailer
{
    public ConcurrentQueue<IdentityMail> Sent { get; } = new();

    public Task SendAsync(IdentityMail mail, CancellationToken ct)
    {
        Sent.Enqueue(mail);
        return Task.CompletedTask;
    }

    public IdentityMail Last(string to, IdentityMailKind kind) =>
        Sent.Last(mail => mail.To == to && mail.Kind == kind);
}

internal sealed class IdentityHost : IAsyncDisposable
{
    private IdentityHost(WebApplication app, Mailbox mailbox)
    {
        App = app;
        Mailbox = mailbox;
        Client = new HttpClient { BaseAddress = new(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) };
    }

    public WebApplication App { get; }
    public Mailbox Mailbox { get; }
    public HttpClient Client { get; }

    public static async Task<IdentityHost> StartAsync(TestDatabase database, int loginPermits = 1000)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Identity:Web:LoginPermitsPerMinute"] = loginPermits.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Identity:Web:MailPermitsPerMinute"] = "1000"
        });
        var mailbox = new Mailbox();
        builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(database.ConnectionString));
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddSingleton<IIdentityMailer>(mailbox);
        builder.Services.AddIdentityModule(builder.Configuration);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapIdentity();
        await app.StartAsync();
        return new(app, mailbox);
    }

    public async Task<HttpResponseMessage> PostAsync(string path, string? json, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        configure?.Invoke(request);
        return await Client.SendAsync(request);
    }

    // Registers, confirms through the captured mail and signs in.
    public async Task<BrowserSession> SignUpAsync(string email, string roles = "\"Shipper\",\"Driver\"",
        string password = "correct-horse-42")
    {
        using var registered = await PostAsync("/api/v1/auth/register",
            $$"""{"email":"{{email}}","password":"{{password}}","displayName":"Тест","roles":[{{roles}}]}""");
        Assert.Equal(System.Net.HttpStatusCode.Accepted, registered.StatusCode);
        var mail = Mailbox.Last(email, IdentityMailKind.ConfirmEmail);
        using var verified = await PostAsync("/api/v1/auth/verify-email",
            JsonSerializer.Serialize(new { userId = mail.UserId, token = mail.Token }));
        Assert.Equal(System.Net.HttpStatusCode.NoContent, verified.StatusCode);
        return await LoginAsync(email, password);
    }

    public async Task<BrowserSession> LoginAsync(string email, string password, string? mfaCode = null)
    {
        using var response = await PostAsync("/api/v1/auth/login",
            JsonSerializer.Serialize(new { email, password, mfaCode }));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await BrowserSession.FromAsync(response);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }
}

// Mimics the browser: keeps the HttpOnly refresh cookie and the CSRF cookie, holds the access token in memory.
internal sealed record BrowserSession(string AccessToken, string RefreshCookie, string CsrfCookie, JsonElement Profile)
{
    public static async Task<BrowserSession> FromAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var cookies = response.Headers.GetValues("Set-Cookie").ToArray();
        Assert.Contains(cookies, cookie => cookie.StartsWith("__Secure-wc-refresh=", StringComparison.Ordinal) &&
            cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
            cookie.Contains("secure", StringComparison.OrdinalIgnoreCase) &&
            cookie.Contains("path=/api/v1/auth", StringComparison.OrdinalIgnoreCase));
        return new(json.RootElement.GetProperty("accessToken").GetString()!, Value(cookies, "__Secure-wc-refresh"),
            Value(cookies, "wc-csrf"), json.RootElement.GetProperty("profile").Clone());
    }

    public void Authorize(HttpRequestMessage request) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

    public void CookieRequest(HttpRequestMessage request, bool csrf = true, string? origin = null)
    {
        request.Headers.Add("Cookie", $"__Secure-wc-refresh={RefreshCookie}; wc-csrf={CsrfCookie}");
        if (csrf)
        {
            request.Headers.Add("X-CSRF-Token", CsrfCookie);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
    }

    public Guid UserId => Profile.GetProperty("id").GetGuid();

    private static string Value(string[] cookies, string name) =>
        cookies.Single(cookie => cookie.StartsWith(name + "=", StringComparison.Ordinal))
            .Split(';')[0][(name.Length + 1)..];
}

// RFC 6238 TOTP for the administrator's authenticator key (Base32, SHA-1, 30 s, 6 digits).
internal static class Totp
{
    public static string Code(string base32Key, DateTimeOffset now)
    {
        byte[] key = Base32(base32Key);
        long counter = now.ToUnixTimeSeconds() / 30;
        byte[] message = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(message);
        }

        byte[] hash = HMACSHA1.HashData(key, message);
        int offset = hash[^1] & 0x0f;
        int binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static byte[] Base32(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (char character in value.TrimEnd('=').ToUpperInvariant())
        {
            buffer = (buffer << 5) | alphabet.IndexOf(character, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. bytes];
    }
}
