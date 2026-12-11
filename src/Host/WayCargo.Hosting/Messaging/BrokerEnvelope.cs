using System.Text.Json;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;

namespace WayCargo.Hosting.Messaging;

public static class BrokerEnvelope
{
    public static IntegrationEvent<T> ReadEvent<T>(this ReceivedMessage message, Func<T, Guid> aggregateId)
        where T : IIntegrationEventPayload
    {
        if (message.Body.Length is 0 or > 65_536 ||
            !Guid.TryParseExact(message.MessageId, "D", out var id) || id == Guid.Empty ||
            JsonSerializer.Deserialize<IntegrationEvent<T>>(message.Body, WireJson.Options) is not { } envelope ||
            envelope.EventId != id || envelope.Type != message.RoutingKey ||
            envelope.SchemaVersion != IntegrationEvent<T>.CurrentSchemaVersion ||
            envelope.AggregateId == Guid.Empty || envelope.AggregateVersion < 1 ||
            envelope.OccurredAt == default || envelope.Payload is null || aggregateId(envelope.Payload) != envelope.AggregateId)
            throw new InvalidDataException("Invalid broker event envelope.");
        return envelope;
    }
}
