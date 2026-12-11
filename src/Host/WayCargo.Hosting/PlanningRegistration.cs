using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using StackExchange.Redis;

using WayCargo.Fleet.Application;
using WayCargo.Fleet.Infrastructure;
using WayCargo.Matching.Application;
using WayCargo.Matching.Infrastructure;
using WayCargo.Packing.Application;
using WayCargo.Routing.Infrastructure;
using WayCargo.Trips.Application;
using WayCargo.Trips.Infrastructure;

namespace WayCargo.Hosting;

public static class PlanningRegistration
{
    public static IServiceCollection AddWayCargoPlanning(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Postgres")))
            throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
        var redis = ConfigurationOptions.Parse(configuration.GetConnectionString("Redis")
            ?? throw new InvalidOperationException("ConnectionStrings:Redis is required."));
        redis.AbortOnConnectFail = false;

        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redis));
        services.AddScoped<FleetCommandScope>();
        services.AddScoped<IFleetCommandScope>(provider => provider.GetRequiredService<FleetCommandScope>());
        services.AddScoped<IFleetPostgresScope>(provider => provider.GetRequiredService<FleetCommandScope>());
        services.AddScoped<TripsCommandScope>();
        services.AddScoped<ITripsCommandScope>(provider => provider.GetRequiredService<TripsCommandScope>());
        services.AddScoped<ITripsPostgresScope>(provider => provider.GetRequiredService<TripsCommandScope>());
        services.AddSingleton<IMatchingOutbox, MatchingOutbox>();
        return services.AddFleet()
            .AddRouting(configuration.GetSection("Geoapify"))
            .AddTrips()
            .AddPacking()
            .AddMatching(configuration.GetSection("Matching:PassBudget").Get<PassBudget>(),
                configuration.GetSection("Matching:SearchLimits").Get<SearchLimits>());
    }
}
