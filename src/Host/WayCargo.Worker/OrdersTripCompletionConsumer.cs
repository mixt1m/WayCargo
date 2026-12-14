using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Hosting.Messaging;
using WayCargo.Orders.Application;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Worker;

internal sealed class OrdersTripCompletionConsumer(RabbitMqConsumer broker, IServiceScopeFactory scopes)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        broker.RunResilientAsync(new(BrokerTopology.OrdersTripCompletion, BrokerTopology.OrdersTripCompletionBindings,
            1, HandleAsync), stoppingToken);

    private async Task HandleAsync(ReceivedMessage message, CancellationToken ct)
    {
        var completed = message.ReadEvent<TripChanged>(static payload => payload.TripId);
        if (message.RoutingKey != TripsEventTypes.Completed || completed.Payload.State != TripState.Completed)
            throw new InvalidDataException("Expected a trip completion event.");

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var unit = services.GetRequiredService<PostgresUnitOfWork>();
        var inbox = services.GetRequiredService<PostgresInbox>();
        var applications = services.GetRequiredService<ApplicationMaintenance>();
        await unit.ExecuteAsync(async token =>
        {
            if (await inbox.TryRecordAsync(BrokerTopology.OrdersTripCompletion, completed.EventId, token))
                await applications.OnTripCompletedAsync(completed.AggregateId, token);
            return true;
        }, ct);
    }
}
