using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Npgsql;

namespace WayCargo.BuildingBlocks.Persistence.Messaging;

public sealed class OutboxOptions
{
    public int BatchSize { get; set; } = 100;
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);
    // Messages past this many attempts stay in the table as dead letters until replayed.
    public int MaxAttempts { get; set; } = 10;

    public void Validate()
    {
        if (BatchSize is < 1 or > 1000 || Lease <= TimeSpan.Zero || PollInterval <= TimeSpan.Zero ||
            RetryBaseDelay <= TimeSpan.Zero || RetryMaxDelay < RetryBaseDelay || MaxAttempts < 1)
        {
            throw new InvalidOperationException("Outbox options are out of range.");
        }
    }
}

public sealed record ClaimedMessage(long Position, int Attempts, OutboxMessage Message);

// Returning means the broker confirmed a routable message. Any failure throws.
public interface IMessagePublisher
{
    bool IsAvailable => true;
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}

public sealed class PostgresOutboxStore(NpgsqlDataSource dataSource)
{
    // Each claim takes a lease, so a crashed dispatcher's messages become visible again.
    public async Task<IReadOnlyList<ClaimedMessage>> ClaimAsync(Guid owner, OutboxOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var command = dataSource.CreateCommand("""
            WITH next AS (
              SELECT position FROM platform.outbox
              WHERE published_at IS NULL AND attempts < $3 AND available_at <= clock_timestamp()
                AND (lease_until IS NULL OR lease_until < clock_timestamp())
              ORDER BY available_at, position
              LIMIT $2
              FOR UPDATE SKIP LOCKED)
            UPDATE platform.outbox AS o
            SET lease_owner = $1, lease_until = clock_timestamp() + $4, attempts = o.attempts + 1
            FROM next WHERE o.position = next.position
            RETURNING o.position, o.attempts, o.message_id, o.routing_key, o.aggregate_id, o.aggregate_version,
              o.correlation_id, o.body
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = owner });
        command.Parameters.Add(new NpgsqlParameter { Value = options.BatchSize });
        command.Parameters.Add(new NpgsqlParameter { Value = options.MaxAttempts });
        command.Parameters.Add(new NpgsqlParameter { Value = options.Lease });
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<ClaimedMessage> claimed = [];
        while (await reader.ReadAsync(ct))
        {
            claimed.Add(new(reader.GetInt64(0), reader.GetInt32(1), new(reader.GetGuid(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.GetString(7))));
        }

        claimed.Sort(static (left, right) => left.Position.CompareTo(right.Position));
        return claimed;
    }

    public async Task MarkPublishedAsync(long position, Guid owner, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE platform.outbox
            SET published_at = clock_timestamp(), lease_owner = NULL, lease_until = NULL, last_error = NULL
            WHERE position = $1 AND lease_owner = $2
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = position });
        command.Parameters.Add(new NpgsqlParameter { Value = owner });
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkFailedAsync(long position, Guid owner, TimeSpan retryAfter, string error, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE platform.outbox
            SET lease_owner = NULL, lease_until = NULL, available_at = clock_timestamp() + $3, last_error = $4
            WHERE position = $1 AND lease_owner = $2
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = position });
        command.Parameters.Add(new NpgsqlParameter { Value = owner });
        command.Parameters.Add(new NpgsqlParameter { Value = retryAfter });
        command.Parameters.Add(new NpgsqlParameter { Value = error.Length <= 200 ? error : error[..200] });
        await command.ExecuteNonQueryAsync(ct);
    }

    // Controlled replay of dead letters. Returns the number of messages made available again.
    public async Task<int> ReplayDeadAsync(int maxAttempts, IReadOnlyCollection<Guid>? messageIds, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE platform.outbox SET attempts = 0, available_at = clock_timestamp(), last_error = NULL
            WHERE published_at IS NULL AND attempts >= $1 AND ($2::uuid[] IS NULL OR message_id = ANY($2))
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = maxAttempts });
        command.Parameters.Add(new NpgsqlParameter<Guid[]?> { TypedValue = messageIds?.ToArray() });
        return await command.ExecuteNonQueryAsync(ct);
    }
}

public sealed partial class OutboxDispatcher(PostgresOutboxStore store, IMessagePublisher publisher,
    OutboxOptions options, TimeProvider clock, ILogger<OutboxDispatcher> logger) : BackgroundService
{
    private readonly Guid _owner = Guid.CreateVersion7();

    // Publishes one claimed batch and returns its size.
    public async Task<int> DispatchOnceAsync(CancellationToken ct)
    {
        var batch = await store.ClaimAsync(_owner, options, ct);
        foreach (var claimed in batch)
        {
            try
            {
                await publisher.PublishAsync(claimed.Message, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var delay = RetryDelay(claimed.Attempts);
                LogPublishFailed(logger, claimed.Message.MessageId, claimed.Message.RoutingKey, claimed.Attempts,
                    exception.GetType().Name);
                await store.MarkFailedAsync(claimed.Position, _owner, delay, exception.GetType().Name,
                    CancellationToken.None);
                continue;
            }

            await store.MarkPublishedAsync(claimed.Position, _owner, CancellationToken.None);
        }

        return batch.Count;
    }

    public TimeSpan RetryDelay(int attempts)
    {
        double factor = Math.Pow(2, Math.Clamp(attempts - 1, 0, 30));
        var delay = TimeSpan.FromTicks((long)Math.Min(options.RetryBaseDelay.Ticks * factor, options.RetryMaxDelay.Ticks));
        return delay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        options.Validate();
        while (!stoppingToken.IsCancellationRequested)
        {
            int count = 0;
            try
            {
                if (publisher.IsAvailable)
                    count = await DispatchOnceAsync(stoppingToken);
            }
            catch (NpgsqlException exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogClaimFailed(logger, exception.GetType().Name);
            }

            if (count < options.BatchSize)
            {
                await Task.Delay(options.PollInterval, clock, stoppingToken);
            }
        }
    }

    [LoggerMessage(LogLevel.Warning, "Outbox message {MessageId} ({RoutingKey}) failed on attempt {Attempt}: {Error}.")]
    private static partial void LogPublishFailed(ILogger logger, Guid messageId, string routingKey, int attempt,
        string error);

    [LoggerMessage(LogLevel.Warning, "Outbox claim failed: {Error}. It will be retried.")]
    private static partial void LogClaimFailed(ILogger logger, string error);
}
