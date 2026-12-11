using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Npgsql;

using WayCargo.Matching.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

internal sealed partial class MatchingRecovery(NpgsqlDataSource database, IMatchingOutbox outbox, TimeProvider clock,
    ILogger<MatchingRecovery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RecoverAsync(stoppingToken);
            }
            catch (NpgsqlException exception) when (!stoppingToken.IsCancellationRequested)
            {
                RecoveryFailed(logger, exception.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(10), clock, stoppingToken);
        }
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Keep the search settings and cursor. Only RabbitMQ deliveries run the computation.
        await using var command = new NpgsqlCommand("""
            WITH expired AS (
                SELECT id FROM matching.jobs
                WHERE state = 'Running' AND lease_until < clock_timestamp()
                ORDER BY lease_until, id LIMIT 100 FOR UPDATE SKIP LOCKED
            )
            UPDATE matching.jobs AS j SET state = 'Queued', version = version + 1, lease = NULL, lease_until = NULL
            FROM expired WHERE j.id = expired.id RETURNING j.id
            """, connection, transaction);
        List<Guid> jobs = [];
        await using (var rows = await command.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
                jobs.Add(rows.GetGuid(0));
        }

        foreach (var job in jobs)
            await outbox.AppendAsync(new(job), transaction, ct);
        await transaction.CommitAsync(ct);
    }

    [LoggerMessage(LogLevel.Warning, "Matching lease recovery failed ({Error}). It will be retried.")]
    private static partial void RecoveryFailed(ILogger logger, string error);
}
