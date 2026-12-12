using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using WayCargo.BuildingBlocks.Persistence;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Contracts.V1;

namespace WayCargo.Cargo.Infrastructure;

public static class CargoRegistration
{
    // The host registers NpgsqlDataSource, Identity readers and the Orders IApplicationInvalidationPort.
    // The API host maps CargoEndpoints.MapCargo; the Worker adds AddCargoExpiryWorker.
    public static IServiceCollection AddCargoModule(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Cargo").Get<CargoSettings>() ?? new();
        if (settings.MaxPageSize is < 1 or > 100 || settings.ExpiryBatchSize is < 1 or > 1000 ||
            settings.ExpiryInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Cargo settings are out of range.");
        }

        services.AddPlatformPersistence();
        services.TryAddSingleton(settings);
        services.TryAddScoped<ICargoTransaction, CargoTransaction>();
        services.TryAddScoped<ICargoStore, PostgresCargoStore>();
        services.TryAddScoped<CargoCommands>();
        services.TryAddScoped<CargoQueries>();
        services.TryAddScoped<CargoExpiry>();
        services.TryAddScoped<ICargoReadService, CargoReadService>();
        services.TryAddScoped<ICargoTitleReader, PostgresCargoTitleReader>();
        services.AddCargoProjectionSource();
        services.TryAddScoped<ICargoAssignmentPort, CargoAssignment>();
        return services;
    }

    public static IServiceCollection AddCargoProjectionSource(this IServiceCollection services)
    {
        services.TryAddScoped<PostgresCargoCardSource>();
        services.TryAddScoped<ICargoCardProjectionSource>(provider => provider.GetRequiredService<PostgresCargoCardSource>());
        return services;
    }

    public static IServiceCollection AddCargoExpiryWorker(this IServiceCollection services)
    {
        services.AddHostedService<CargoExpiryWorker>();
        return services;
    }
}

// Ends publications whose time has come; Matching and Orders learn about it through cargo.expired.v1.
internal sealed partial class CargoExpiryWorker(IServiceScopeFactory scopes, CargoSettings settings,
    ILogger<CargoExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            int expired = 0;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                expired = await scope.ServiceProvider.GetRequiredService<CargoExpiry>().SweepAsync(stoppingToken);
                if (expired > 0)
                {
                    Expired(expired);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                SweepFailed(exception);
            }

            // A full batch means more may be due right away.
            if (expired < settings.ExpiryBatchSize)
            {
                await Task.Delay(settings.ExpiryInterval, stoppingToken);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Expired {Count} cargo publications.")]
    private partial void Expired(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cargo expiry sweep failed; it will run again.")]
    private partial void SweepFailed(Exception exception);
}
