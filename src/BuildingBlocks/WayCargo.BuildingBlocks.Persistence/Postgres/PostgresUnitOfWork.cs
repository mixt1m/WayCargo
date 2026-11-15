using System.Data;

using Npgsql;

namespace WayCargo.BuildingBlocks.Persistence.Postgres;

// One READ COMMITTED transaction per command scope. Module adapters bind their
// EF contexts and Npgsql commands to CurrentTransaction; only the outermost
// ExecuteAsync commits or rolls back. A scope must not run commands in parallel.
public sealed class PostgresUnitOfWork(NpgsqlDataSource dataSource)
{
    private NpgsqlTransaction? _transaction;

    public NpgsqlTransaction? CurrentTransaction => _transaction;

    public NpgsqlTransaction RequireTransaction() => _transaction ??
        throw new InvalidOperationException("The operation requires the shared PostgreSQL transaction.");

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct) =>
        ExecuteAsync(work, static _ => true, ct);

    // shouldCommit lets callers roll back an expected failure without throwing.
    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, Func<T, bool> shouldCommit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(shouldCommit);
        if (_transaction is not null)
        {
            return await work(ct);
        }

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        _transaction = transaction;
        try
        {
            T result;
            try
            {
                result = await work(ct);
            }
            catch
            {
                await RollbackQuietlyAsync(transaction);
                throw;
            }

            if (shouldCommit(result))
            {
                // A failed commit has an unknown outcome; callers retry with the same idempotency key.
                await transaction.CommitAsync(ct);
            }
            else
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            return result;
        }
        finally
        {
            _transaction = null;
        }
    }

    public NpgsqlCommand CreateCommand(string sql) => _transaction is { Connection: { } connection } transaction
        ? new NpgsqlCommand(sql, connection, transaction)
        : dataSource.CreateCommand(sql);

    // Database time, also after waiting for locks inside the current transaction.
    public async Task<DateTimeOffset> DatabaseNowAsync(CancellationToken ct)
    {
        await using var command = CreateCommand("SELECT clock_timestamp()");
        var value = await command.ExecuteScalarAsync(ct);
        return value is DateTime { Kind: DateTimeKind.Utc } utc
            ? new DateTimeOffset(utc)
            : throw new InvalidOperationException("PostgreSQL returned an unexpected timestamp.");
    }

    private static async Task RollbackQuietlyAsync(NpgsqlTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            // The connection is discarded; PostgreSQL aborts the transaction on its own.
        }
    }
}
