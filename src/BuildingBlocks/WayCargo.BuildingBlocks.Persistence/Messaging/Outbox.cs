using System.Text.Json;
using System.Text.RegularExpressions;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Postgres;

namespace WayCargo.BuildingBlocks.Persistence.Messaging;

// RoutingKey doubles as the topic routing key in waycargo.events.v1. Body is stored as
// text so the broker receives exactly the serialized bytes. It is the
// complete JSON message: an event envelope or a command such as matching.compute.v1.
public sealed record OutboxMessage(Guid MessageId, string RoutingKey, Guid? AggregateId, long? AggregateVersion,
    Guid? CorrelationId, string Body)
{
    public static OutboxMessage FromEvent<TPayload>(IntegrationEvent<TPayload> message)
        where TPayload : IIntegrationEventPayload
    {
        ArgumentNullException.ThrowIfNull(message);
        return new(message.EventId, message.Type, message.AggregateId, message.AggregateVersion,
            message.CorrelationId, JsonSerializer.Serialize(message, WireJson.Options));
    }
}

public sealed partial class PostgresOutbox(PostgresUnitOfWork unitOfWork)
{
    public Task AppendAsync<TPayload>(IntegrationEvent<TPayload> message, CancellationToken ct)
        where TPayload : IIntegrationEventPayload =>
        AppendAsync(OutboxMessage.FromEvent(message), unitOfWork.RequireTransaction(), ct);

    public Task AppendAsync(OutboxMessage message, CancellationToken ct) =>
        AppendAsync(message, unitOfWork.RequireTransaction(), ct);

    // For module adapters that hold the caller's transaction explicitly.
    public static async Task AppendAsync(OutboxMessage message, NpgsqlTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(transaction);
        if (message.MessageId == Guid.Empty || !IsRoutingKey(message.RoutingKey))
        {
            throw new ArgumentException("The outbox message needs an ID and a versioned routing key.", nameof(message));
        }

        await using var command = new NpgsqlCommand("""
            INSERT INTO platform.outbox (message_id, routing_key, aggregate_id, aggregate_version, correlation_id,
              body, created_at, available_at)
            VALUES ($1, $2, $3, $4, $5, $6, clock_timestamp(), clock_timestamp())
            """, transaction.Connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = message.MessageId });
        command.Parameters.Add(new NpgsqlParameter { Value = message.RoutingKey });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)message.AggregateId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)message.AggregateVersion ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)message.CorrelationId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = message.Body });
        await command.ExecuteNonQueryAsync(ct);
    }

    public static bool IsRoutingKey(string? value) => value is { Length: <= 255 } && RoutingKeyPattern().IsMatch(value);

    [GeneratedRegex("^[a-z0-9-]+(\\.[a-z0-9-]+)*\\.v[1-9][0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex RoutingKeyPattern();
}

// A SQL consumer records the event and its effect in one transaction.
public sealed class PostgresInbox(PostgresUnitOfWork unitOfWork)
{
    // False means the event was already processed; the consumer acknowledges it without effect.
    public async Task<bool> TryRecordAsync(string consumer, Guid eventId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        unitOfWork.RequireTransaction();
        await using var command = unitOfWork.CreateCommand("""
            INSERT INTO platform.inbox (consumer, event_id, processed_at) VALUES ($1, $2, clock_timestamp())
            ON CONFLICT DO NOTHING
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = consumer });
        command.Parameters.Add(new NpgsqlParameter { Value = eventId });
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }
}
