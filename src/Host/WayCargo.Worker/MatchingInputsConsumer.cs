using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Hosting.Messaging;
using WayCargo.Matching.Infrastructure;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Worker;

internal sealed class MatchingInputsConsumer(RabbitMqConsumer broker, IServiceScopeFactory scopes) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        broker.RunResilientAsync(new(BrokerTopology.MatchingInputs, BrokerTopology.MatchingInputBindings, 1, HandleAsync),
            stoppingToken);

    private async Task HandleAsync(ReceivedMessage message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var unit = services.GetRequiredService<PostgresUnitOfWork>();
        var inbox = services.GetRequiredService<PostgresInbox>();
        var invalidation = services.GetRequiredService<RecommendationInvalidation>();
        await unit.ExecuteAsync(async token =>
        {
            if (message.RoutingKey == FleetEventTypes.Revised)
            {
                var change = message.ReadEvent<VehicleRevised>(payload => payload.VehicleId);
                if (change.Payload.DriverId == Guid.Empty) throw new InvalidDataException("Missing vehicle owner.");
                if (await inbox.TryRecordAsync(BrokerTopology.MatchingInputs, change.EventId, token))
                    await invalidation.InvalidateVehicleAsync(change.AggregateId, change.Payload.DriverId,
                        change.AggregateVersion, unit.RequireTransaction(), token);
            }
            else
            {
                if (!BrokerTopology.MatchingInputBindings.Contains(message.RoutingKey))
                    throw new InvalidDataException("Unsupported Matching input event.");
                var change = message.ReadEvent<TripChanged>(payload => payload.TripId);
                if (change.Payload.DriverId == Guid.Empty) throw new InvalidDataException("Missing trip owner.");
                if (await inbox.TryRecordAsync(BrokerTopology.MatchingInputs, change.EventId, token))
                    await invalidation.InvalidateTripAsync(change.AggregateId, change.Payload.DriverId,
                        change.AggregateVersion, unit.RequireTransaction(), token);
            }
            return true;
        }, ct);
    }
}
