using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Npgsql;

using WayCargo.BuildingBlocks.Persistence;
using WayCargo.Tracking.Application;

namespace WayCargo.Tracking.Infrastructure;

public static class TrackingRegistration
{
    public static IServiceCollection AddTrackingStorage(this IServiceCollection services, TrackingOptions? options = null)
    {
        options ??= new();
        if (!options.IsValid())
        {
            throw new ArgumentException("Invalid Tracking configuration.", nameof(options));
        }

        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddDbContextFactory<TrackingDbContext>((provider, database) =>
            ConfigureDatabase(database, provider.GetRequiredService<NpgsqlDataSource>()));
        services.AddPlatformPersistence();
        services.TryAddScoped<IGpsStore, PostgresGpsStore>();
        return services;
    }

    public static IServiceCollection AddTrackingCleanup(this IServiceCollection services) =>
        services.AddHostedService<TrackingCleanup>();

    public static void ConfigureDatabase(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "tracking"));
}

internal sealed class TrackingCleanup(IServiceScopeFactory scopes, TrackingOptions options, TimeProvider clock,
    ILogger<TrackingCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(options.CleanupIntervalSeconds);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IGpsStore>();
                var count = await store.DeleteExpiredAsync(clock.GetUtcNow().AddDays(-options.RetentionDays),
                    options.CleanupBatchSize, stoppingToken);
                if (count == options.CleanupBatchSize)
                {
                    delay = TimeSpan.FromSeconds(1);
                }
            }
            catch (NpgsqlException) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Tracking retention cleanup failed. It will be retried.");
            }

            await Task.Delay(delay, clock, stoppingToken);
        }
    }
}
