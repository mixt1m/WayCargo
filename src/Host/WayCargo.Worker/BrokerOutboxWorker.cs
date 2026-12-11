using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.Hosting.Messaging;
using WayCargo.Notifications.Infrastructure;

namespace WayCargo.Worker;

internal sealed partial class BrokerOutboxWorker(RabbitMqConsumer broker, OutboxDispatcher dispatcher,
    ILogger<BrokerOutboxWorker> logger) : BackgroundService, IHealthCheck
{
    private volatile bool _topologyDeclared;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await BrokerTopology.DeclareAsync(broker, NotificationDelivery.Consumer,
                    NotificationDelivery.Bindings, stoppingToken);
                _topologyDeclared = true;
                break;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                TopologyUnavailable(logger, exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        stoppingToken.ThrowIfCancellationRequested();
        await dispatcher.StartAsync(stoppingToken);
        try
        {
            await dispatcher.ExecuteTask!.WaitAsync(stoppingToken);
        }
        finally
        {
            _topologyDeclared = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await dispatcher.StopAsync(timeout.Token);
        }
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct) =>
        Task.FromResult(_topologyDeclared ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy());

    [LoggerMessage(LogLevel.Warning, "RabbitMQ topology unavailable ({Error}). Outbox startup will retry.")]
    private static partial void TopologyUnavailable(ILogger logger, string error);
}
