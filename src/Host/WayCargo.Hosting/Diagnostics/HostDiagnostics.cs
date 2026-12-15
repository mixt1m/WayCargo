using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Npgsql;

using Prometheus;

using MongoDB.Bson;
using MongoDB.Driver;

using StackExchange.Redis;

using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Json;

using WayCargo.Hosting.Projections;
using WayCargo.Hosting.Messaging;

namespace WayCargo.Hosting.Diagnostics;

public static class HostDiagnostics
{
    private const string Ready = "ready";

    public static void AddWayCargoDiagnostics(this WebApplicationBuilder builder)
    {
        if (builder.Configuration.GetConnectionString("Postgres") is { Length: > 0 } postgres)
        {
            builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(postgres));
        }

        builder.Logging.ClearProviders();
        builder.Services.AddSerilog((_, config) => config
            .MinimumLevel.Is(builder.Configuration.GetValue("WayCargo:MinimumLogLevel", LogEventLevel.Information))
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.With<RemoveRequestPath>()
            .WriteTo.Console(new JsonFormatter(renderMessage: true)));

        Metrics.ConfigureMeterAdapter(options => options.InstrumentFilterPredicate = instrument =>
            instrument.Meter.Name is ProjectionDelivery.MeterName or "System.Runtime" or "WayCargo.Matching" or "WayCargo.Routing" ||
            (instrument.Meter.Name == "Microsoft.AspNetCore.Hosting" &&
                instrument.Name == "http.server.request.duration"));
        builder.Services.AddHostedService<InitializeMetrics>();

        builder.Services.AddHealthChecks()
            .AddCheck<PostgresReadiness>("postgres", tags: [Ready], timeout: TimeSpan.FromSeconds(3));
    }

    public static void MapWayCargoDiagnostics(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            // ASP.NET Core generates the identifier locally. Do not copy arbitrary header values into logs.
            string correlationId = context.TraceIdentifier;
            context.Response.Headers["X-Correlation-ID"] = correlationId;
            using var scope = app.Logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId });
            await next(context);
        });
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(Ready) })
            .AllowAnonymous();
        app.MapMetrics().AllowAnonymous();
    }

    public static IServiceCollection AddWayCargoDependencyChecks(this IServiceCollection services, bool worker)
    {
        var health = services.AddHealthChecks();
        health.AddCheck<RabbitReadiness>("rabbitmq", worker ? HealthStatus.Unhealthy : HealthStatus.Degraded,
            tags: [Ready]);
        health.AddCheck<RedisReadiness>("redis", HealthStatus.Degraded, tags: [Ready], timeout: TimeSpan.FromSeconds(3));
        if (worker)
            health.AddCheck<MongoReadiness>("mongo", tags: [Ready], timeout: TimeSpan.FromSeconds(3));
        return services;
    }

    private sealed class InitializeMetrics : IHostedService
    {
        // The default registry starts its Meter listener on first collection.
        // Start listening before the first background delivery can be processed.
        public Task StartAsync(CancellationToken cancellationToken) =>
            Metrics.DefaultRegistry.CollectAndExportAsTextAsync(Stream.Null, cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RabbitReadiness(RabbitMqConnection broker) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct) =>
            Task.FromResult(broker.IsOpen ? HealthCheckResult.Healthy() : new HealthCheckResult(context.Registration.FailureStatus));
    }

    private sealed class RedisReadiness(IConnectionMultiplexer redis) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct)
        {
            await redis.GetDatabase().PingAsync().WaitAsync(ct);
            return HealthCheckResult.Healthy();
        }
    }

    private sealed class MongoReadiness(IMongoDatabase mongo) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct)
        {
            await mongo.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: ct);
            return HealthCheckResult.Healthy();
        }
    }

    private sealed class PostgresReadiness(IServiceProvider services) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct)
        {
            var database = services.GetService<NpgsqlDataSource>();
            if (database is null)
            {
                return HealthCheckResult.Unhealthy();
            }

            try
            {
                await using var check = database.CreateCommand(
                    "SELECT EXISTS (SELECT 1 FROM platform.__ef_migrations)");
                return await check.ExecuteScalarAsync(ct) is true
                    ? HealthCheckResult.Healthy()
                    : HealthCheckResult.Unhealthy();
            }
            catch (NpgsqlException)
            {
                return HealthCheckResult.Unhealthy();
            }
        }
    }

    private sealed class RemoveRequestPath : ILogEventEnricher
    {
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory) =>
            logEvent.RemovePropertyIfPresent("RequestPath");
    }
}
