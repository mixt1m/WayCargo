using System.Net;
using System.Text;
using System.Text.Json;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Infrastructure;

namespace WayCargo.Cargo.Tests;

public sealed class GigaChatTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uses_utf8_and_reuses_token_until_expiry_margin(bool milliseconds)
    {
        var clock = new ReplayClock();
        int oauth = 0;
        using var replay = new GigaChatReplay(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth", StringComparison.Ordinal))
            {
                Assert.Equal("https://ngw.devices.sberbank.ru:9443/api/v2/oauth", request.RequestUri.AbsoluteUri);
                Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
                Assert.Equal("c3ludGhldGlj", request.Headers.Authorization?.Parameter);
                Assert.True(Guid.TryParse(Assert.Single(request.Headers.GetValues("RqUID")), out _));
                Assert.Equal("scope=GIGACHAT_API_PERS", await request.Content!.ReadAsStringAsync(ct));
                oauth++;
                var expires = clock.GetUtcNow().AddMinutes(30);
                return GigaChatReplay.Token(oauth, milliseconds ? expires.ToUnixTimeMilliseconds() : expires.ToUnixTimeSeconds());
            }

            Assert.Equal("https://api.giga.chat/v1/chat/completions", request.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal($"fixture-{oauth}", request.Headers.Authorization?.Parameter);
            Assert.Equal("utf-8", request.Content!.Headers.ContentType?.CharSet);
            string json = await request.Content.ReadAsStringAsync(ct);
            Assert.Contains("Мебель", json);
            using var completion = JsonDocument.Parse(json);
            var root = completion.RootElement;
            Assert.Equal("GigaChat-2", root.GetProperty("model").GetString());
            Assert.Equal(512, root.GetProperty("max_tokens").GetInt32());
            Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
            var user = root.GetProperty("messages")[1];
            Assert.Equal("user", user.GetProperty("role").GetString());
            using var facts = JsonDocument.Parse(user.GetProperty("content").GetString()!);
            Assert.Equal(2, facts.RootElement.GetProperty("pieceCount").GetInt32());
            Assert.Equal(20m, facts.RootElement.GetProperty("totalMassKg").GetDecimal());
            return GigaChatReplay.Completion();
        });
        using var generator = new GigaChatGenerator(replay, Options(), clock);
        var user = Guid.NewGuid();
        Assert.Equal("Два места.", (await generator.GenerateAsync(user, Facts(), CancellationToken.None)).Value);
        clock.Now += TimeSpan.FromMinutes(29);
        Assert.True((await generator.GenerateAsync(user, Facts(), CancellationToken.None)).IsSuccess);
        Assert.Equal(1, oauth);
        clock.Now += TimeSpan.FromSeconds(31);
        Assert.True((await generator.GenerateAsync(user, Facts(), CancellationToken.None)).IsSuccess);
        Assert.Equal(2, oauth);
    }

    [Fact]
    public async Task Completion_401_refreshes_once_and_a_rejected_oauth_key_isnt_retried()
    {
        var clock = new ReplayClock();
        int oauth = 0;
        int chat = 0;
        using var replay = new GigaChatReplay((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v2/oauth")
            {
                return Task.FromResult(++oauth <= 2
                    ? GigaChatReplay.Token(oauth, clock.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds())
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            chat++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });
        using var generator = new GigaChatGenerator(replay, Options(), clock);
        Assert.Equal(ErrorCodes.ProviderUnavailable,
            (await generator.GenerateAsync(Guid.NewGuid(), Facts(), CancellationToken.None)).Error.Code);
        Assert.Equal(2, oauth);
        Assert.Equal(2, chat);
        Assert.Equal(ErrorCodes.ProviderUnavailable,
            (await generator.GenerateAsync(Guid.NewGuid(), Facts(), CancellationToken.None)).Error.Code);
        Assert.Equal(3, oauth);
        Assert.Equal(2, chat);
    }

    [Theory]
    [InlineData(429, "", ErrorCodes.QuotaExceeded)]
    [InlineData(500, "", ErrorCodes.ProviderUnavailable)]
    [InlineData(200, "not json", ErrorCodes.InvalidProviderResponse)]
    [InlineData(200, "{\"choices\":[]}", ErrorCodes.InvalidProviderResponse)]
    [InlineData(200, "{\"choices\":[{\"message\":{\"content\":\" \"},\"finish_reason\":\"stop\"}]}", ErrorCodes.InvalidProviderResponse)]
    [InlineData(200, "{\"choices\":[{\"message\":{\"content\":\"Text\"},\"finish_reason\":\"length\"}]}", ErrorCodes.InvalidProviderResponse)]
    public async Task Maps_provider_failures(int status, string body, string code)
    {
        var clock = new ReplayClock();
        using var replay = new GigaChatReplay((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/api/v2/oauth"
            ? GigaChatReplay.Token(1, clock.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds())
            : GigaChatReplay.Json(body, (HttpStatusCode)status)));
        using var generator = new GigaChatGenerator(replay, Options(), clock);
        var result = await generator.GenerateAsync(Guid.NewGuid(), Facts(), CancellationToken.None);
        Assert.Equal(code, result.Error.Code);
    }

    [Fact]
    public async Task Deadline_cancels_the_http_request()
    {
        var options = Options();
        options.TimeoutSeconds = 1;
        using var replay = new GigaChatReplay(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return GigaChatReplay.Completion();
        });
        using var generator = new GigaChatGenerator(replay, options, new ReplayClock());
        var result = await generator.GenerateAsync(Guid.NewGuid(), Facts(), CancellationToken.None);
        Assert.Equal(ErrorCodes.ProviderUnavailable, result.Error.Code);
    }

    [Fact]
    public async Task One_generation_runs_one_waits_and_excess_is_rejected()
    {
        var ct = CancellationToken.None;
        var clock = new ReplayClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int oauth = 0;
        int chats = 0;
        using var replay = new GigaChatReplay(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v2/oauth")
                return GigaChatReplay.Token(++oauth, clock.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds());

            chats++;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return GigaChatReplay.Completion();
        });
        var options = Options();
        options.QueueLimit = 1;
        using var generator = new GigaChatGenerator(replay, options, clock);
        var first = generator.GenerateAsync(Guid.NewGuid(), Facts(), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var second = generator.GenerateAsync(Guid.NewGuid(), Facts(), ct);
        var third = await generator.GenerateAsync(Guid.NewGuid(), Facts(), ct);
        Assert.Equal(ErrorCodes.QuotaExceeded, third.Error.Code);
        Assert.Equal(1, chats);
        release.SetResult();
        Assert.All(await Task.WhenAll(first, second), result => Assert.True(result.IsSuccess));
        Assert.Equal(2, chats);
        Assert.Equal(1, oauth);
    }

    [Fact]
    public async Task Limits_each_user_and_the_total_number_of_admitted_generations()
    {
        var clock = new ReplayClock();
        var options = Options();
        options.RequestsPerDay = 2;
        options.RequestsPerUserPerMinute = 1;
        using var replay = new GigaChatReplay((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/api/v2/oauth"
            ? GigaChatReplay.Token(1, clock.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds())
            : GigaChatReplay.Completion()));
        using var generator = new GigaChatGenerator(replay, options, clock);
        var ct = CancellationToken.None;
        var user = Guid.NewGuid();
        Assert.True((await generator.GenerateAsync(user, Facts(), ct)).IsSuccess);
        Assert.Equal(ErrorCodes.QuotaExceeded, (await generator.GenerateAsync(user, Facts(), ct)).Error.Code);
        Assert.True((await generator.GenerateAsync(Guid.NewGuid(), Facts(), ct)).IsSuccess);
        Assert.Equal(ErrorCodes.QuotaExceeded, (await generator.GenerateAsync(Guid.NewGuid(), Facts(), ct)).Error.Code);
    }

    private static GigaChatOptions Options() => new() { Enabled = true, AuthorizationKey = "c3ludGhldGlj" };
    private static CargoDescriptionFacts Facts() => new("Мебель", 2, 20m, 1m,
        [new(2, true, new(1000, 1000, 500), 10m, 0.5m, [], false, null, null, true, true)]);

    private sealed class ReplayClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

internal sealed class GigaChatReplay(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    : HttpMessageHandler, IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);

    public static HttpResponseMessage Token(int id, long expires) =>
        Json(JsonSerializer.Serialize(new { access_token = $"fixture-{id}", expires_at = expires }));

    public static HttpResponseMessage Completion() =>
        Json("""{"choices":[{"message":{"role":"assistant","content":"Два места."},"finish_reason":"stop"}]}""");

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
