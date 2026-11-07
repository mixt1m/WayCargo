using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

using WayCargo.Fleet.Application;
using WayCargo.Fleet.Contracts.V1;

namespace WayCargo.Fleet.Infrastructure;

public static class FleetRegistration
{
    public static IServiceCollection AddFleet(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDbContextFactory<FleetDbContext>((provider, options) =>
            ConfigureDatabase(options, provider.GetRequiredService<NpgsqlDataSource>()));
        services.AddScoped<IVehicleStore, PostgresVehicleStore>();
        services.AddScoped<IVehicleReadService>(provider => provider.GetRequiredService<IVehicleStore>());
        services.AddScoped<VehicleCommands>();
        services.AddScoped<VehicleQueries>();
        return services;
    }

    public static void ConfigureDatabase(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "fleet"));
}
