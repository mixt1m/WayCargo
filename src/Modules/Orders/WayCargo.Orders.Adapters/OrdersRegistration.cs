using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using WayCargo.BuildingBlocks.Persistence;
using WayCargo.Orders.Application;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Orders.Infrastructure;

public static class OrdersRegistration
{
    // Composition supplies the real contract ports and their shared transaction adapters.
    public static IServiceCollection AddOrdersModule(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Orders").Get<OrdersSettings>() ?? new();
        if (settings.ApplicationLifetime <= TimeSpan.Zero || settings.ApplicationLifetime > TimeSpan.FromDays(30) ||
            settings.BatchSize is < 1 or > 1000 || settings.SweepInterval <= TimeSpan.Zero)
            throw new InvalidOperationException("Orders settings are out of range.");
        services.AddPlatformPersistence();
        services.TryAddSingleton(settings);
        services.TryAddSingleton<IOrdersFingerprint, OrdersFingerprint>();
        services.TryAddScoped<IOrdersScope, OrdersScope>();
        services.TryAddScoped<PostgresOrdersStore>();
        services.TryAddScoped<IOrdersStore>(provider => provider.GetRequiredService<PostgresOrdersStore>());
        services.TryAddScoped<IOrderStore>(provider => provider.GetRequiredService<PostgresOrdersStore>());
        services.TryAddScoped<ITripOrderStatusReader>(provider => provider.GetRequiredService<PostgresOrdersStore>());
        services.TryAddScoped<OrderAccess>();
        services.TryAddScoped<OrderLifecycle>();
        services.TryAddScoped<IOrderReadService>(provider => provider.GetRequiredService<OrderAccess>());
        services.AddOrdersProjectionSource();
        services.TryAddScoped<ITrackingAccessPolicy>(provider => provider.GetRequiredService<OrderAccess>());
        services.TryAddScoped<IOrderDisputePort>(provider => provider.GetRequiredService<OrderLifecycle>());
        services.TryAddScoped<OrdersEvents>();
        services.TryAddScoped<ApplicationCommands>();
        services.TryAddScoped<ApplicationQueries>();
        services.TryAddScoped<ApplicationMaintenance>();
        services.TryAddScoped<IApplicationInvalidationPort>(provider => provider.GetRequiredService<ApplicationMaintenance>());
        return services;
    }

    public static IServiceCollection AddOrdersProjectionSource(this IServiceCollection services)
    {
        services.TryAddScoped<IOrderHistoryProjectionSource, PostgresOrderHistorySource>();
        return services;
    }

    public static IServiceCollection AddOrdersExpiryWorker(this IServiceCollection services) => services.AddHostedService<OrdersExpiryWorker>();

    public static IServiceCollection AddOrderAutoCloseWorker(this IServiceCollection services) =>
        services.AddHostedService<OrderAutoCloseWorker>();
}

internal sealed partial class OrderAutoCloseWorker(IServiceScopeFactory scopes, OrdersSettings settings,
    ILogger<OrderAutoCloseWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(settings.SweepInterval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<OrderLifecycle>().SweepAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { SweepFailed(exception); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Order auto-close sweep failed.")]
    private partial void SweepFailed(Exception exception);
}

internal sealed partial class OrdersExpiryWorker(IServiceScopeFactory scopes, OrdersSettings settings,
    ILogger<OrdersExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ApplicationMaintenance>().SweepAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { SweepFailed(exception); }
            await Task.Delay(settings.SweepInterval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Orders expiry sweep failed.")]
    private partial void SweepFailed(Exception exception);
}
