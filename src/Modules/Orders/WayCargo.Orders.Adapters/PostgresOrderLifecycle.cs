using System.Collections.Immutable;
using System.Text.Json;

using Npgsql;
using NpgsqlTypes;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Orders.Application;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;

namespace WayCargo.Orders.Infrastructure;

public sealed partial class PostgresOrdersStore : IOrderStore, ITripOrderStatusReader
{
    public async Task<bool> HasOutstandingOrdersAsync(Guid tripId, CancellationToken ct)
    {
        scope.RequireTransaction();
        await using var command = Command("""
            SELECT EXISTS (SELECT 1 FROM orders.orders
                WHERE trip_id=$1 AND state IN ('Confirmed','Loaded','InTransit'))
            """, tripId);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<OrderRecord?> ReadOrderAsync(Guid id, ReadMode mode, CancellationToken ct)
    {
        if (mode == ReadMode.ForUpdate) scope.RequireTransaction();
        var rows = await ReadOrdersAsync("SELECT snapshot::text FROM orders.orders WHERE id=$1" +
            (mode == ReadMode.ForUpdate ? " FOR UPDATE" : ""), ct, id);
        return rows.SingleOrDefault();
    }

    public async Task SaveOrderAsync(OrderRecord order, long expectedVersion, Guid? actorId, string? auditReason, CancellationToken ct)
    {
        scope.RequireTransaction();
        await using var update = Command("""
            UPDATE orders.orders SET version=$3,state=$4,snapshot=$5::jsonb,auto_close_at=$6,has_open_dispute=$7
            WHERE id=$1 AND version=$2
            """, order.Id, expectedVersion, order.Version, order.State.ToString(),
            JsonSerializer.Serialize(order, WireJson.Options),
            Nullable(order.State == OrderState.Delivered ? order.DeliveredAt?.AddHours(72) : null, NpgsqlDbType.TimestampTz),
            order.HasOpenDispute);
        if (await update.ExecuteNonQueryAsync(ct) != 1) throw new ContractFailure(ErrorCodes.StaleVersion, order.Id);
        await using var history = Command("""
            INSERT INTO orders.order_history(order_id,version,state,occurred_at,actor_id,reason)
            VALUES ($1,$2,$3,$4,$5,$6)
            """, order.Id, order.Version, order.State.ToString(), order.UpdatedAt,
            Nullable(actorId, NpgsqlDbType.Uuid), Nullable(auditReason ?? order.Reason, NpgsqlDbType.Text));
        await history.ExecuteNonQueryAsync(ct);
    }

    public Task<ImmutableArray<OrderRecord>> ListOrdersAsync(Guid actor, bool driver, bool shipper, bool admin,
        Guid? after, int limit, CancellationToken ct) => admin
        // Administrators page through every order, so the newest come first.
        ? ReadOrdersAsync("""
            SELECT snapshot::text FROM orders.orders WHERE id < $1 ORDER BY id DESC LIMIT $2
            """, ct, after ?? Guid.AllBitsSet, limit)
        : ReadOrdersAsync("""
            SELECT snapshot::text FROM orders.orders
            WHERE (($2 AND driver_id=$1) OR ($3 AND shipper_id=$1)) AND id > $4
            ORDER BY id LIMIT $5
            """, ct, actor, driver, shipper, after ?? Guid.Empty, limit);

    public async Task<ImmutableArray<OrderHistoryEntry>> HistoryAsync(Guid id, long after, int limit, CancellationToken ct)
    {
        await using var command = Command("""
            SELECT version,state,occurred_at,actor_id,reason FROM orders.order_history
            WHERE order_id=$1 AND version > $2 ORDER BY version LIMIT $3
            """, id, after, limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = ImmutableArray.CreateBuilder<OrderHistoryEntry>();
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetInt64(0), Enum.Parse<OrderState>(reader.GetString(1)), reader.GetFieldValue<DateTimeOffset>(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        return rows.ToImmutable();
    }

    public async Task<ImmutableArray<Guid>> DueOrdersAsync(int limit, CancellationToken ct)
    {
        await using var command = Command("""
            SELECT id FROM orders.orders WHERE state='Delivered' AND NOT has_open_dispute
                AND auto_close_at <= statement_timestamp() ORDER BY auto_close_at,id LIMIT $1
            """, limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = ImmutableArray.CreateBuilder<Guid>();
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetGuid(0));
        return rows.ToImmutable();
    }

    private async Task<ImmutableArray<OrderRecord>> ReadOrdersAsync(string sql, CancellationToken ct, params object[] parameters)
    {
        await using var command = Command(sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = ImmutableArray.CreateBuilder<OrderRecord>();
        while (await reader.ReadAsync(ct))
            rows.Add(JsonSerializer.Deserialize<OrderRecord>(reader.GetString(0), WireJson.Options)!);
        return rows.ToImmutable();
    }

    private static NpgsqlParameter Nullable(object? value, NpgsqlDbType type) =>
        new() { NpgsqlDbType = type, Value = value ?? DBNull.Value };
}
