using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Cargo.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.TestKit;

namespace WayCargo.Cargo.Tests;

public sealed class CargoDescriptionEndpointTests
{
    private const string Request = """
        {"title":"Мебель","groups":[{"quantity":2,"cuboid":true,"massKg":"10.250",
          "allowedOrientations":["XYZ","YXZ"],"stackable":true,"uniformMass":true,"constraintsKnown":false,
          "size":{"lengthMm":1000,"widthMm":500,"heightMm":500},"maxTopMassKg":null,
          "requiredTemperature":{"minCelsius":"3","maxCelsius":"8"}}]}
        """;

    [Fact]
    public async Task Only_an_active_confirmed_shipper_can_send_validated_facts()
    {
        var ct = CancellationToken.None;
        var actors = new TestActors();
        Guid shipper = actors.Add(BusinessRole.Shipper);
        Guid driver = actors.Add(BusinessRole.Driver);
        Guid admin = actors.Add(BusinessRole.Administrator);
        Guid suspended = actors.Add(BusinessRole.Shipper);
        actors.Suspend(suspended);
        Guid unconfirmed = actors.Add(BusinessRole.Shipper);
        actors.Users[unconfirmed] = actors.Users[unconfirmed] with { EmailConfirmed = false };
        int calls = 0;
        using var replay = new GigaChatReplay(async (request, token) =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath == "/api/v2/oauth")
                return GigaChatReplay.Token(1, DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds());

            using var provider = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            using var facts = JsonDocument.Parse(provider.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            Assert.Equal(new[] { "title", "pieceCount", "totalMassKg", "totalVolumeM3", "groups" },
                facts.RootElement.EnumerateObject().Select(property => property.Name));
            Assert.Equal(20.5m, facts.RootElement.GetProperty("totalMassKg").GetDecimal());
            Assert.Equal(0.5m, facts.RootElement.GetProperty("totalVolumeM3").GetDecimal());
            var group = facts.RootElement.GetProperty("groups")[0];
            Assert.Equal(JsonValueKind.Null, group.GetProperty("maxTopMassKg").ValueKind);
            Assert.Equal(3m, group.GetProperty("requiredTemperature").GetProperty("minCelsius").GetDecimal());
            Assert.False(group.TryGetProperty("id", out _));
            Assert.False(group.TryGetProperty("tags", out _));
            return GigaChatReplay.Completion();
        });
        await using var app = await StartAsync(actors, replay, ct);
        using var client = Client(app);
        using var anonymous = await PostAsync(client, null, Request, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        foreach (Guid actor in new[] { driver, admin, suspended, unconfirmed })
        {
            using var denied = await PostAsync(client, actor, Request, ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        foreach (string title in new[] { "Товар для example@waycargo.test", "Мебель, ул. Примерная 8", "Мебель +7 (901) 123-45-67",
            "Иван Иванович Иванов", "Иван Иванов" })
        {
            using var privateTitle = await PostAsync(client, shipper, Request.Replace("Мебель", title, StringComparison.Ordinal), ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, privateTitle.StatusCode);
        }
        using var excessField = await PostAsync(client, shipper, Request.Insert(1, "\"pickup\":{},"), ct);
        Assert.Equal(HttpStatusCode.BadRequest, excessField.StatusCode);
        using var invalidQuantity = await PostAsync(client, shipper, Request.Replace("\"quantity\":2", "\"quantity\":0", StringComparison.Ordinal), ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidQuantity.StatusCode);
        using var tooLarge = await PostAsync(client, shipper, Request + new string(' ', 32 * 1024), ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal(0, calls);

        using var allowed = await PostAsync(client, shipper, Request, ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.True(allowed.Headers.CacheControl?.NoStore);
        using var answer = JsonDocument.Parse(await allowed.Content.ReadAsStringAsync(ct));
        Assert.Equal("Два места.", answer.RootElement.GetProperty("description").GetString());
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_or_missing_credentials_returns_problem_without_request(bool enabled)
    {
        var ct = CancellationToken.None;
        var actors = new TestActors();
        Guid shipper = actors.Add(BusinessRole.Shipper);
        using var replay = new GigaChatReplay((_, _) => throw new InvalidOperationException("Unexpected HTTP call."));
        await using var app = await StartAsync(actors, replay, ct, enabled, key: "");
        using var client = Client(app);
        using var result = await PostAsync(client, shipper, Request, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.Equal("application/problem+json", result.Content.Headers.ContentType?.MediaType);
        using var answer = JsonDocument.Parse(await result.Content.ReadAsStringAsync(ct));
        Assert.Equal("ProviderUnavailable", answer.RootElement.GetProperty("code").GetString());
    }

    private static async Task<WebApplication> StartAsync(TestActors actors, GigaChatReplay replay, CancellationToken ct,
        bool enabled = true, string key = "c3ludGhldGlj")
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration["GigaChat:Enabled"] = enabled.ToString();
        builder.Configuration["GigaChat:AuthorizationKey"] = key;
        builder.Services.AddTestIdentity(actors);
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddCargoDescription(builder.Configuration);
        builder.Services.AddHttpClient(GigaChatGenerator.ClientName).ConfigurePrimaryHttpMessageHandler(() => replay);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCargoDescription();
        await app.StartAsync(ct);
        return app;
    }

    private static HttpClient Client(WebApplication app) => new() { BaseAddress = new(app.Urls.Single()) };

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, Guid? actor, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ai/cargo-description");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (actor is { } id)
            request.Headers.Add(TestAuthentication.Header, id.ToString());
        return await client.SendAsync(request, ct);
    }
}
