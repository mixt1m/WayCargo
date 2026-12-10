using RabbitMQ.Client;

using WayCargo.Hosting.Messaging;

namespace WayCargo.Hosting.Projections;

// Operator entry point. Replay one parked message after removing the cause of the failure.
public sealed class ProjectionDeadLetterReplay(RabbitMqConnection connection)
{
    public async Task<bool> ReplayOneAsync(CancellationToken ct)
    {
        string queue = "waycargo." + ProjectionDelivery.Consumer;
        var broker = await connection.GetAsync(ct);
        await using var channel = await broker.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        var message = await channel.BasicGetAsync(queue + ".dlq", autoAck: false, ct);
        if (message is null) return false;

        var properties = new BasicProperties(message.BasicProperties);
        properties.Headers = new Dictionary<string, object?>(properties.Headers ?? new Dictionary<string, object?>());
        properties.Headers.Remove(RabbitMqConsumer.DeliveryHeader);
        await channel.BasicPublishAsync(string.Empty, queue, mandatory: true, properties, message.Body, ct);
        // If this acknowledgement is lost, the parked message can be replayed again safely.
        await channel.BasicAckAsync(message.DeliveryTag, multiple: false, ct);
        return true;
    }
}
