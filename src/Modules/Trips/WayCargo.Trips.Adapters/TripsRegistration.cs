using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Trips.Application;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Trips.Infrastructure;

public static class TripsRegistration
{
    public static IServiceCollection AddTrips(this IServiceCollection services)
    {
        services.AddDbContextFactory<TripsDbContext>((provider, options) =>
            ConfigureDatabase(options, provider.GetRequiredService<NpgsqlDataSource>()));
        services.AddScoped<PostgresTripStore>();
        services.AddScoped<ITripStore>(provider => provider.GetRequiredService<PostgresTripStore>());
        services.AddScoped<ITripAvailabilityReader>(provider => provider.GetRequiredService<PostgresTripStore>());
        services.AddSingleton<ITripFingerprint, TripFingerprint>();
        services.AddScoped<TripCommands>();
        services.AddScoped<TripQueries>();
        services.AddScoped<TripPlanner>();
        services.AddScoped<IInitialTripPlanner>(provider => provider.GetRequiredService<TripPlanner>());
        services.AddScoped<TripEvents>();
        services.AddScoped<TripPorts>();
        services.AddScoped<ITripSnapshotReader>(provider => provider.GetRequiredService<TripPorts>());
        services.AddScoped<ITripPlanPort>(provider => provider.GetRequiredService<TripPorts>());
        services.AddScoped<IInitialTripPort>(provider => provider.GetRequiredService<TripPorts>());
        services.AddScoped<ITripOrderLifecyclePort>(provider => provider.GetRequiredService<TripPorts>());
        services.AddScoped<ITripReplanner, TripReplanner>();
        return services;
    }

    public static void ConfigureDatabase(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "trips"));
}

internal sealed class TripFingerprint : ITripFingerprint
{
    public string Sha256<T>(T value) => WireJson.Sha256(value);
}
