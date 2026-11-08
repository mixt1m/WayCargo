using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Routing.Presentation;

namespace WayCargo.Routing.Tests;

public sealed class RoutingEndpointsTests
{
    [Fact]
    public async Task Geocoding_requires_auth_and_returns_contract_responses()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter("geocoding", limiter =>
        {
            limiter.PermitLimit = 20;
            limiter.Window = TimeSpan.FromMinutes(1);
        }));
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddSingleton<IGeocoder, Geocoder>();
        builder.Services.AddSingleton<IAddressAutocompleteProvider, Geocoder>();

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapRoutingGeocoding("geocoding");
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        using var unauthorized = await client.GetAsync("/api/v1/geo/suggestions?text=test");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        client.DefaultRequestHeaders.Add("X-Test-Identity", "synthetic");
        using var suggestions = await client.GetAsync("/api/v1/geo/suggestions?text=test");
        suggestions.EnsureSuccessStatusCode();
        Assert.True(suggestions.Headers.CacheControl?.NoStore);
        var results = await suggestions.Content.ReadFromJsonAsync<GeocodeCandidate[]>(WireJson.Options);
        Assert.Equal("amenity", Assert.Single(results!).Kind);

        using var missing = await client.GetAsync("/api/v1/geo/reverse?lat=54&lon=101");
        Assert.Equal(HttpStatusCode.NoContent, missing.StatusCode);

        using var invalid = await client.GetAsync("/api/v1/geo/reverse?lat=91&lon=101");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        var problem = await invalid.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ErrorCodes.InvalidInput, problem.GetProperty("code").GetString());

        using var limited = await client.GetAsync("/api/v1/geo/search?text=test");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        problem = await limited.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ErrorCodes.QuotaExceeded, problem.GetProperty("code").GetString());
    }

    private sealed class Geocoder : IGeocoder, IAddressAutocompleteProvider
    {
        public Task<ImmutableArray<GeocodeCandidate>> SuggestAsync(string text, int limit, CancellationToken ct) =>
            Task.FromResult<ImmutableArray<GeocodeCandidate>>(
                [new(new(54, 101), "Synthetic POI", "ru", null, "amenity", null, null, null)]);

        public Task<ImmutableArray<GeocodeCandidate>> SearchAsync(string text, int limit, CancellationToken ct) =>
            throw new ContractFailure(ErrorCodes.QuotaExceeded);

        public Task<GeocodeCandidate?> ReverseAsync(Point point, CancellationToken ct) =>
            Task.FromResult<GeocodeCandidate?>(null);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.ContainsKey("X-Test-Identity"))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "synthetic")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
