using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Routing.Infrastructure;

public static class RoutingRegistration
{
    public static IServiceCollection AddRouting(this IServiceCollection services, IConfigurationSection geoapify)
    {
        services.AddOptions<GeoapifyOptions>().Bind(geoapify)
            .Validate(options => options.IsValid(), "Invalid Geoapify settings.")
            .ValidateOnStart();

        services.AddHttpClient(GeoapifyTransport.ClientName, client =>
        {
            client.BaseAddress = new Uri("https://api.geoapify.com/");
            client.Timeout = Timeout.InfiniteTimeSpan;
        })
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ActivityHeadersPropagator = null
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IGeoapifyState, RedisGeoapifyState>();
        services.AddSingleton<GeoapifyTransport>();
        services.AddSingleton<GeoapifyProvider>();
        services.AddSingleton<IGeocoder>(provider => provider.GetRequiredService<GeoapifyProvider>());
        services.AddSingleton<IAddressAutocompleteProvider>(provider => provider.GetRequiredService<GeoapifyProvider>());
        // The demo data host registers synthetic routes first.
        services.TryAddSingleton<IRoutingProvider>(provider => provider.GetRequiredService<GeoapifyProvider>());
        services.AddSingleton<PostgisRouteGeometry>();
        return services;
    }
}
