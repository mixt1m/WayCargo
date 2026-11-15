using System.Text.Json;

using Npgsql;

using WayCargo.BuildingBlocks.Infrastructure;

namespace WayCargo.BuildingBlocks.Persistence.Postgres;

public sealed record IdempotencyKey(Guid ActorId, string Operation, string Key, string RequestHash)
{
    public const int MaxOperationLength = 100;
    public const int MaxKeyLength = 128;
    public const int MaxHashLength = 128;

    public void Validate()
    {
        if (ActorId == Guid.Empty || Operation is not { Length: > 0 and <= MaxOperationLength } ||
            Key is not { Length: > 0 and <= MaxKeyLength } || RequestHash is not { Length: > 0 and <= MaxHashLength })
        {
            throw new ArgumentException("The idempotency key is incomplete or too long.");
        }
    }
}

// Response is null only for a committed reservation without a stored result.
public sealed record IdempotencyReplay<T>(string RequestHash, T? Response) where T : class;

// Rows live next to the business change: reserve, change and complete in one transaction.
// A failed command rolls back its reservation, so a retry runs the command again.
public sealed class PostgresIdempotencyStore(PostgresUnitOfWork unitOfWork)
{
    // Null means the key is now reserved by the current transaction. A concurrent
    // reservation of the same key waits here until the other transaction ends.
    public async Task<IdempotencyReplay<T>?> ReserveAsync<T>(IdempotencyKey key, CancellationToken ct) where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        unitOfWork.RequireTransaction();
        await using (var insert = Command("""
            INSERT INTO platform.idempotency (actor_id, operation, idempotency_key, request_hash, created_at)
            VALUES ($1, $2, $3, $4, clock_timestamp())
            ON CONFLICT DO NOTHING
            """, key))
        {
            if (await insert.ExecuteNonQueryAsync(ct) == 1)
            {
                return null;
            }
        }

        return await FindAsync<T>(key, ct) ??
            throw new InvalidOperationException("The idempotency row disappeared during reservation.");
    }

    public async Task<IdempotencyReplay<T>?> FindAsync<T>(IdempotencyKey key, CancellationToken ct) where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        await using var select = Command("""
            SELECT request_hash, response::text FROM platform.idempotency
            WHERE actor_id = $1 AND operation = $2 AND idempotency_key = $3
            """, key with { RequestHash = string.Empty }, includeHash: false);
        await using var reader = await select.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var response = reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<T>(reader.GetString(1), WireJson.Options);
        return new(reader.GetString(0), response);
    }

    public async Task CompleteAsync<T>(IdempotencyKey key, T response, CancellationToken ct) where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(response);
        key.Validate();
        unitOfWork.RequireTransaction();
        await using var update = Command("""
            UPDATE platform.idempotency SET response = CAST($5 AS jsonb), completed_at = clock_timestamp()
            WHERE actor_id = $1 AND operation = $2 AND idempotency_key = $3 AND request_hash = $4 AND response IS NULL
            """, key);
        update.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(response, WireJson.Options) });
        if (await update.ExecuteNonQueryAsync(ct) != 1)
        {
            throw new InvalidOperationException("The idempotency key was not reserved by this transaction.");
        }
    }

    private NpgsqlCommand Command(string sql, IdempotencyKey key, bool includeHash = true)
    {
        var command = unitOfWork.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter { Value = key.ActorId });
        command.Parameters.Add(new NpgsqlParameter { Value = key.Operation });
        command.Parameters.Add(new NpgsqlParameter { Value = key.Key });
        if (includeHash)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = key.RequestHash });
        }

        return command;
    }
}
