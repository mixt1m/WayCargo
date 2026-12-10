using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using MongoDB.Driver;

using WayCargo.Hosting.Messaging;

namespace WayCargo.Hosting.Projections;

public sealed class MongoProjectionOptions
{
    public string ConnectionString { get; set; } = "mongodb://localhost:27017";
    public string Database { get; set; } = "waycargo_read";
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

public static class ProjectionRegistration
{
    public static IServiceCollection AddMongoProjections(this IServiceCollection services, IConfiguration section)
    {
        var options = section.Get<MongoProjectionOptions>() ?? new();
        if (string.IsNullOrWhiteSpace(options.ConnectionString) || string.IsNullOrWhiteSpace(options.Database) ||
            options.OperationTimeout <= TimeSpan.Zero || options.OperationTimeout > TimeSpan.FromMinutes(1))
            throw new InvalidOperationException("MongoDB projection options are out of range.");

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMongoClient>(_ =>
        {
            MongoClientSettings settings;
            try
            {
                settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                throw new InvalidOperationException("The MongoDB connection string is invalid.");
            }
            settings.ServerSelectionTimeout = options.OperationTimeout;
            settings.ConnectTimeout = options.OperationTimeout;
            settings.SocketTimeout = options.OperationTimeout;
            settings.ReadConcern = ReadConcern.Majority;
            settings.WriteConcern = WriteConcern.WMajority.With(journal: true);
            return new MongoClient(settings);
        });
        services.TryAddSingleton(provider => provider.GetRequiredService<IMongoClient>().GetDatabase(options.Database));
        services.TryAddSingleton<MongoReadModels>();
        services.TryAddScoped<ProjectionDelivery>();
        services.TryAddScoped<ProjectionRebuild>();
        return services;
    }

    public static IServiceCollection AddMongoProjectionConsumer(this IServiceCollection services)
    {
        services.TryAddSingleton<ProjectionDeadLetterReplay>();
        return services.AddHostedService<ProjectionConsumer>();
    }
}

internal sealed partial class ProjectionConsumer(RabbitMqConsumer broker, IServiceScopeFactory scopes,
    MongoReadModels models, ILogger<ProjectionConsumer> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(ConsumeAsync(stoppingToken), InitializeIndexesAsync(stoppingToken));

    private async Task ConsumeAsync(CancellationToken ct)
    {
        var subscription = new ConsumerSubscription(ProjectionDelivery.Consumer, ProjectionDelivery.Bindings, 4, DeliverAsync);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await broker.RunAsync(subscription, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                Retry(logger, "subscription", exception.GetType().Name);
            }
            if (!ct.IsCancellationRequested) await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    private async Task DeliverAsync(ReceivedMessage message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ProjectionDelivery>().ProcessAsync(message, ct);
    }

    private async Task InitializeIndexesAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await models.EnsureIndexesAsync(ct);
                return;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                Retry(logger, "indexes", exception.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Projection worker will retry {Operation} after {Error}.")]
    private static partial void Retry(ILogger logger, string operation, string error);
}
