using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Hosting.Messaging;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Matching.Infrastructure;

namespace WayCargo.Worker;

internal sealed class MatchingBrokerConsumer(RabbitMqConsumer broker, IServiceScopeFactory scopes)
    : IMatchingCommandConsumer
{
    public Task ConsumeAsync(string routingKey, int maxConcurrentDeliveries,
        Func<ComputeMatching, CancellationToken, Task> handle, CancellationToken ct) =>
        broker.RunResilientAsync(new(BrokerTopology.MatchingCommands, [routingKey], checked((ushort)maxConcurrentDeliveries),
            (message, token) =>
            {
                if (message.RoutingKey != routingKey ||
                    JsonSerializer.Deserialize<ComputeMatching>(message.Body, WireJson.Options) is not { } command ||
                    command.JobId == Guid.Empty)
                    throw new InvalidDataException("Invalid Matching command.");
                return handle(command, token);
            }), ct);

    public Task ConsumeCargoAsync(Func<IntegrationEvent<CargoChanged>, NpgsqlTransaction, CancellationToken, Task> handle,
        CancellationToken ct) =>
        broker.RunResilientAsync(new(BrokerTopology.MatchingCargo, BrokerTopology.MatchingCargoBindings, 1,
            async (message, token) =>
            {
                var change = message.ReadEvent<CargoChanged>(static payload => payload.CargoId);
                await using var scope = scopes.CreateAsyncScope();
                var unit = scope.ServiceProvider.GetRequiredService<PostgresUnitOfWork>();
                var inbox = scope.ServiceProvider.GetRequiredService<PostgresInbox>();
                await unit.ExecuteAsync(async transactionToken =>
                {
                    if (await inbox.TryRecordAsync(BrokerTopology.MatchingCargo, change.EventId, transactionToken))
                        await handle(change, unit.RequireTransaction(), transactionToken);
                    return true;
                }, token);
            }), ct);
}
