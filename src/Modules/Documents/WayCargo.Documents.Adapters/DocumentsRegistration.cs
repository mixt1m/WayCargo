using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using WayCargo.BuildingBlocks.Persistence;
using WayCargo.Documents.Application;
using WayCargo.Documents.Contracts.V1;

namespace WayCargo.Documents.Infrastructure;

public static class DocumentsRegistration
{
    public static IServiceCollection AddDocumentReaders(this IServiceCollection services)
    {
        services.AddPlatformPersistence();
        services.TryAddScoped<IDocumentTransaction, DocumentTransaction>();
        services.TryAddScoped<IDocumentStore, PostgresDocumentStore>();
        services.TryAddScoped<IDocumentReader, DocumentReader>();
        return services;
    }

    // The host registers NpgsqlDataSource, Identity readers, Fleet IVehicleReadService and Orders IOrderReadService.
    // The API host maps DocumentEndpoints.MapDocuments; the Worker adds AddDocumentOrphanSweeper.
    public static IServiceCollection AddDocumentsModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDocumentObjectStorage(configuration);
        services.TryAddScoped<DocumentAccess>();
        services.TryAddScoped<DocumentCommands>();
        services.TryAddScoped<DocumentQueries>();
        services.TryAddScoped<OrphanSweeper>();
        return services;
    }

    private static void AddDocumentObjectStorage(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Documents").Get<DocumentSettings>() ?? new();
        if (settings.DownloadUrlLifetime <= TimeSpan.Zero || settings.DownloadUrlLifetime > TimeSpan.FromMinutes(5) ||
            settings.OrphanAge < TimeSpan.FromMinutes(1) || settings.SweepBatchSize is < 1 or > 1000 ||
            settings.SweepInterval <= TimeSpan.Zero || settings.MaxPageSize is < 1 or > 100)
        {
            throw new InvalidOperationException("Documents settings are out of range.");
        }

        services.AddDocumentReaders();
        services.TryAddSingleton(settings);
        services.TryAddSingleton<IDocumentObjectStore>(_ =>
            new S3DocumentObjectStore(configuration.GetSection("Documents:S3").Get<S3Options>() ?? new()));
    }

    public static IServiceCollection AddDocumentOrphanSweeper(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDocumentObjectStorage(configuration);
        services.TryAddScoped<OrphanSweeper>();
        services.AddHostedService<OrphanSweeperWorker>();
        return services;
    }
}

internal sealed partial class OrphanSweeperWorker(IServiceScopeFactory scopes, DocumentSettings settings,
    ILogger<OrphanSweeperWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                int removed = await scope.ServiceProvider.GetRequiredService<OrphanSweeper>().SweepAsync(stoppingToken);
                if (removed > 0)
                {
                    Removed(removed);
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                SweepFailed(exception.GetType().Name);
            }

            await Task.Delay(settings.SweepInterval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} orphaned document objects.")]
    private partial void Removed(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Document orphan sweep failed ({ErrorType}); it will run again.")]
    private partial void SweepFailed(string errorType);
}
