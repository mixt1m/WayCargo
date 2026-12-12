using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Presentation;

namespace WayCargo.DemoData;

public sealed class DemoDataException(string message) : Exception(message);

// Keeps confirmation messages inside the process: demo addresses must never receive real mail.
internal sealed class DemoMailbox : IIdentityMailer
{
    private readonly ConcurrentDictionary<string, IdentityMail> messages = new(StringComparer.OrdinalIgnoreCase);

    public Task SendAsync(IdentityMail mail, CancellationToken ct)
    {
        messages[mail.To] = mail;
        return Task.CompletedTask;
    }

    internal IdentityMail? Find(string email) => messages.GetValueOrDefault(email);
}

internal sealed record DemoUser(Guid Id, string Email, string AccessToken);

internal sealed record DemoResponse(JsonElement Body, string? Version)
{
    internal Guid Id => Body.GetProperty("id").GetGuid();
}

// Talks to the API exactly like the web application, so demo data passes every production rule.
internal sealed class DemoClient(HttpClient http, DemoMailbox mailbox, string password)
{
    private const string Root = "/api/v1";
    private readonly HashSet<Guid> created = [];

    internal Guid[] Created => [.. created];

    internal async Task<DemoUser> RegisterAsync(string email, string name, string phone, BusinessRole[] roles, CancellationToken ct)
    {
        await SendAsync(null, HttpMethod.Post, "/auth/register", new RegisterRequest(email, password, name, [.. roles]), ct: ct);
        var mail = mailbox.Find(email);
        // Registration hides an existing address by sending a message without a confirmation token.
        if (mail?.Token is not { } token)
            throw new DemoDataException($"The account {email} already exists. Demo data is created once per database.");
        await SendAsync(null, HttpMethod.Post, "/auth/verify-email", new VerifyEmailRequest(mail.UserId, token), ct: ct);
        var user = await SignInAsync(email, null, ct);
        var profile = await SendAsync(user, HttpMethod.Get, "/users/me", ct: ct);
        await SendAsync(user, HttpMethod.Patch, "/users/me", new { phone }, profile.Version, ct);
        return user;
    }

    internal async Task<DemoUser> SignInAsync(string email, string? authenticatorKey, CancellationToken ct)
    {
        var code = authenticatorKey is null ? null : OneTimeCode(authenticatorKey, DateTimeOffset.UtcNow);
        var login = await SendAsync(null, HttpMethod.Post, "/auth/login", new LoginRequest(email, password, code), ct: ct);
        var session = login.Body.Deserialize<SessionResponse>(WireJson.Options)!;
        return new(session.Profile.Id, email, session.AccessToken);
    }

    internal async Task<DemoResponse> SendAsync(DemoUser? user, HttpMethod method, string path, object? body = null,
        string? version = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, Root + path);
        if (body is HttpContent content)
            request.Content = content;
        else if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: WireJson.Options);
        if (user is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user.AccessToken);
        if (method != HttpMethod.Get)
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        if (version is not null)
            request.Headers.IfMatch.ParseAdd(version);

        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        var json = text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
        if (!response.IsSuccessStatusCode)
        {
            var code = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("code", out var value)
                ? value.GetString() : "no code";
            throw new DemoDataException($"{method} {path} returned {(int)response.StatusCode} ({code}).");
        }
        if (response.StatusCode == HttpStatusCode.Created && json.TryGetProperty("id", out var id))
            created.Add(id.GetGuid());
        return new(json, response.Headers.ETag?.Tag);
    }

    internal async Task<Guid> UploadAsync(DemoUser owner, string purpose, Guid subject, CancellationToken ct)
    {
        var file = new ByteArrayContent(DemoDocument.Pdf($"WayCargo demo document: {purpose}"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        using var form = new MultipartFormDataContent
        {
            { new StringContent(purpose), "purpose" },
            { new StringContent(subject.ToString("D")), "subjectId" },
            { file, "file", "demo.pdf" }
        };
        return (await SendAsync(owner, HttpMethod.Post, "/documents", form, ct: ct)).Id;
    }

    // RFC 6238 with the authenticator defaults: SHA-1, 30 seconds, six digits.
    private static string OneTimeCode(string base32Key, DateTimeOffset now)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var key = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (char character in base32Key.TrimEnd('='))
        {
            buffer = (buffer << 5) | alphabet.IndexOf(char.ToUpperInvariant(character), StringComparison.Ordinal);
            bits += 5;
            if (bits < 8)
                continue;
            bits -= 8;
            key.Add((byte)(buffer >> bits));
            buffer &= (1 << bits) - 1;
        }

        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, now.ToUnixTimeSeconds() / 30);
#pragma warning disable CA5350 // Authenticator applications implement TOTP with HMAC-SHA-1.
        byte[] hash = HMACSHA1.HashData([.. key], counter);
#pragma warning restore CA5350
        int offset = hash[^1] & 0x0f;
        int binary = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset, 4)) & 0x7fff_ffff;
        return (binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }
}
