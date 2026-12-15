using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Application;
using WayCargo.Orders.Presentation;
using WayCargo.TestKit;

namespace WayCargo.Orders.Tests;

public sealed class ApplicationHttpTests(OrdersDatabase fixture) : IClassFixture<OrdersDatabase>
{
    [PostgresFact]
    public async Task HttpEnforcesAuthorizationPreconditionsIdempotencyAndPrivateViews()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        scenario.Register(builder.Services, new OrdersSettings());
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentActor, HeaderActor>();
        builder.Services.AddAuthentication(TestAuthentication.Name)
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuthentication>(TestAuthentication.Name, null);
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddOpenApi(options => options.DescribeOrders("Bearer"));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapTransportApplications();
        app.MapOrders();
        app.MapOpenApi();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        const string root = "/api/v1/transport-applications";
        var recommendation = scenario.First;
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, Guid? actor,
            object? body = null, string? key = null, string? version = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (actor is { } id) request.Headers.Add(TestAuthentication.Header, id.ToString());
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body, WireJson.Options), Encoding.UTF8, "application/json");
            if (key is not null) request.Headers.Add("Idempotency-Key", key);
            if (version is not null) request.Headers.Add("If-Match", version);
            return await client.SendAsync(request);
        }
        using var anonymous = await Send(HttpMethod.Get, root + "/mine", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var noSource = await Send(HttpMethod.Post, root, recommendation.Terms.DriverId, new { }, "no-source");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noSource.StatusCode);
        using var both = await Send(HttpMethod.Post, root, recommendation.Terms.DriverId,
            new { recommendationId = recommendation.Id, primaryCalculationId = Guid.NewGuid() }, "both");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, both.StatusCode);
        using var missingKey = await Send(HttpMethod.Post, root, recommendation.Terms.DriverId, new { recommendationId = recommendation.Id });
        Assert.Equal(HttpStatusCode.BadRequest, missingKey.StatusCode);
        using var created = await Send(HttpMethod.Post, root, recommendation.Terms.DriverId, new { recommendationId = recommendation.Id }, "submit");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("\"1\"", created.Headers.ETag!.Tag);
        var bodyText = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Synthetic location", bodyText);
        Assert.DoesNotContain("eligibility", bodyText);
        Assert.DoesNotContain("contact", bodyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@waycargo.test", bodyText, StringComparison.OrdinalIgnoreCase);
        var idValue = JsonDocument.Parse(bodyText).RootElement.GetProperty("id").GetGuid();
        var path = root + "/" + idValue;
        using var foreign = await Send(HttpMethod.Get, path, scenario.Second.Terms.DriverId);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        foreach (var actor in new[] { scenario.Shipper, recommendation.Terms.DriverId })
        {
            using var pending = await Send(HttpMethod.Get, path, actor);
            Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
            var pendingBody = await pending.Content.ReadAsStringAsync();
            Assert.Contains("Pending", pendingBody, StringComparison.Ordinal);
            Assert.DoesNotContain("@waycargo.test", pendingBody, StringComparison.Ordinal);
            Assert.DoesNotContain("+7 900", pendingBody, StringComparison.Ordinal);
        }
        using var missingVersion = await Send(HttpMethod.Post, path + "/approve", scenario.Shipper, key: "approve");
        Assert.Equal((HttpStatusCode)428, missingVersion.StatusCode);
        using var wrongVersion = await Send(HttpMethod.Post, path + "/approve", scenario.Shipper, key: "approve", version: "\"2\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, wrongVersion.StatusCode);
        using var approved = await Send(HttpMethod.Post, path + "/approve", scenario.Shipper, key: "approve", version: "\"1\"");
        Assert.Equal(HttpStatusCode.Created, approved.StatusCode);
        var order = await approved.Content.ReadAsStringAsync();
        var location = approved.Headers.Location!.ToString();
        using var detail = await Send(HttpMethod.Get, location, scenario.Shipper);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal("\"1\"", detail.Headers.ETag!.Tag);
        Assert.Equal(("Synthetic cargo", "Synthetic Driver", "+7 900 000-00-00", "driver@waycargo.test"), await Contact(detail));
        using var driverDetail = await Send(HttpMethod.Get, location, recommendation.Terms.DriverId);
        Assert.Equal(("Synthetic cargo", "Synthetic Shipper", null, "shipper@waycargo.test"), await Contact(driverDetail));
        static async Task<(string?, string?, string?, string?)> Contact(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var contact = json.RootElement.GetProperty("contact");
            return (json.RootElement.GetProperty("cargoTitle").GetString(),
                contact.GetProperty("displayName").GetString(), contact.GetProperty("phone").GetString(),
                contact.GetProperty("email").GetString());
        }
        using var foreignOrder = await Send(HttpMethod.Get, location, scenario.Second.Terms.DriverId);
        Assert.Equal(HttpStatusCode.NotFound, foreignOrder.StatusCode);
        using var history = await Send(HttpMethod.Get, location + "/history?limit=1", recommendation.Terms.DriverId);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        using var mine = await Send(HttpMethod.Get, "/api/v1/orders/mine?limit=1", scenario.Shipper);
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        var mineText = await mine.Content.ReadAsStringAsync();
        Assert.Contains("Synthetic cargo", mineText);
        Assert.DoesNotContain("+7 900", mineText);
        Assert.DoesNotContain("@waycargo.test", mineText);
        using var missingOrderVersion = await Send(HttpMethod.Post, location + "/cancel", scenario.Shipper,
            new { reason = "Changed plans" }, "cancel");
        Assert.Equal((HttpStatusCode)428, missingOrderVersion.StatusCode);
        using var cancelled = await Send(HttpMethod.Post, location + "/cancel", scenario.Shipper,
            new { reason = "Changed plans" }, "cancel", "\"1\"");
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal("\"2\"", cancelled.Headers.ETag!.Tag);
        using var ended = await Send(HttpMethod.Get, location, recommendation.Terms.DriverId);
        Assert.Equal(("Synthetic cargo", "Synthetic Shipper", null, null), await Contact(ended));
        using var endedForShipper = await Send(HttpMethod.Get, location, scenario.Shipper);
        Assert.Equal(("Synthetic cargo", "Synthetic Driver", null, null), await Contact(endedForShipper));
        using var firstPage = await Send(HttpMethod.Get, location + "/history?limit=1", scenario.Shipper);
        using var firstPageJson = JsonDocument.Parse(await firstPage.Content.ReadAsStringAsync());
        var next = firstPageJson.RootElement.GetProperty("nextCursor").GetString();
        Assert.NotNull(next);
        using var secondPage = await Send(HttpMethod.Get, location + "/history?limit=1&cursor=" + next, scenario.Shipper);
        using var secondPageJson = JsonDocument.Parse(await secondPage.Content.ReadAsStringAsync());
        Assert.Equal("Cancelled", secondPageJson.RootElement.GetProperty("items")[0].GetProperty("state").GetString());
        using var replay = await Send(HttpMethod.Post, path + "/approve", scenario.Shipper, key: "approve", version: "\"1\"");
        Assert.Equal(order, await replay.Content.ReadAsStringAsync());
        using var changedPayload = await Send(HttpMethod.Post, path + "/approve", scenario.Shipper, key: "approve", version: "\"2\"");
        Assert.Equal(HttpStatusCode.Conflict, changedPayload.StatusCode);
        using var incoming = await Send(HttpMethod.Get, $"/api/v1/cargo/{scenario.Cargo.Id}/transport-applications?limit=1", scenario.Shipper);
        Assert.Equal(HttpStatusCode.OK, incoming.StatusCode);
        using var invalidCursor = await Send(HttpMethod.Get, root + "/mine?cursor=invalid", recommendation.Terms.DriverId);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCursor.StatusCode);
        var spec = await client.GetStringAsync("/openapi/v1.json");
        Assert.Contains("Idempotency-Key", spec);
        Assert.Contains("If-Match", spec);
        Assert.Contains("/api/v1/orders/{id}/cancel", spec);
    }
}
