using Npgsql;
using NpgsqlTypes;

using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Orders.Infrastructure;

internal sealed class PostgresOrderHistorySource(NpgsqlDataSource dataSource) : IOrderHistoryProjectionSource
{
    public async Task<long?> GetCurrentVersionAsync(Guid orderId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT version FROM orders.orders WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = orderId });
        return (long?)await command.ExecuteScalarAsync(ct);
    }

    public Task<IReadOnlyList<OrderHistoryRevision>> ReadAsync(Guid orderId, long after, long through,
        int limit, CancellationToken ct) => QueryAsync("""
            SELECT order_id, version, state, occurred_at FROM orders.order_history
            WHERE order_id = $1 AND version > $2 AND version <= $3 ORDER BY version LIMIT $4
            """, limit, ct, new NpgsqlParameter<Guid> { TypedValue = orderId },
            new NpgsqlParameter<long> { TypedValue = after }, new NpgsqlParameter<long> { TypedValue = through });

    public Task<IReadOnlyList<OrderHistoryRevision>> ScanAsync(OrderHistoryPosition? after, int limit, CancellationToken ct) =>
        QueryAsync("""
            SELECT order_id, version, state, occurred_at FROM orders.order_history
            WHERE ($1::uuid IS NULL OR (order_id, version) > ($1, $2))
            ORDER BY order_id, version LIMIT $3
            """, limit, ct,
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)after?.OrderId ?? DBNull.Value },
            new NpgsqlParameter<long> { TypedValue = after?.Version ?? 0 });

    private async Task<IReadOnlyList<OrderHistoryRevision>> QueryAsync(string sql, int limit, CancellationToken ct,
        params NpgsqlParameter[] parameters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<OrderHistoryRevision>();
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetInt64(1), Enum.Parse<OrderState>(reader.GetString(2)),
                reader.GetFieldValue<DateTimeOffset>(3)));
        return rows;
    }
}
