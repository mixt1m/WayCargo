using System.Collections.Immutable;
using System.Text.Json;

using Npgsql;
using NpgsqlTypes;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Application;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;

namespace WayCargo.Orders.Infrastructure;

public sealed partial class PostgresOrdersStore(PostgresUnitOfWork scope) : IOrdersStore
{
    private const string Columns = "id, version, state, submitted::text, eligibility::text, created_at, expires_at, order_id, reason, primary_submitted::text, trip_id";
    public async Task<ApplicationRecord?> GetAsync(Guid id, ReadMode mode, CancellationToken ct)
    {
        if (mode == ReadMode.ForUpdate) scope.RequireTransaction();
        return (await ReadAsync($"SELECT {Columns} FROM orders.transport_applications WHERE id=$1" +
            (mode == ReadMode.ForUpdate ? " FOR UPDATE" : ""), ct, id)).SingleOrDefault();
    }

    public Task<ImmutableArray<ApplicationRecord>> LockCargoAsync(Guid cargoId, CancellationToken ct)
    {
        scope.RequireTransaction();
        return ReadAsync($"SELECT {Columns} FROM orders.transport_applications WHERE cargo_id=$1 AND state='Pending' ORDER BY id FOR UPDATE", ct, cargoId);
    }

    public async Task<ApplicationRecord?> FindPendingForTripAsync(Guid tripId, CancellationToken ct) =>
        (await ReadAsync($"SELECT {Columns} FROM orders.transport_applications WHERE trip_id=$1 AND state='Pending'",
            ct, tripId)).SingleOrDefault();

    public Task<ImmutableArray<ApplicationRecord>> LockSubmissionAsync(Guid cargoId, Guid? tripId, CancellationToken ct)
    {
        scope.RequireTransaction();
        return ReadAsync($"SELECT {Columns} FROM orders.transport_applications WHERE state='Pending' AND " +
            "(cargo_id=$1 OR trip_id=$2) ORDER BY id FOR UPDATE", ct, cargoId, NullableId(tripId));
    }

    public Task<ImmutableArray<ApplicationRecord>> ListAsync(Guid actorId, Guid? cargoId, Guid? after, int limit, CancellationToken ct) =>
        ReadAsync($"SELECT {Columns} FROM orders.transport_applications WHERE " +
            "(($2::uuid IS NULL AND driver_id=$1) OR (cargo_id=$2 AND shipper_id=$1)) AND " +
            "($3::uuid IS NULL OR id > $3) ORDER BY id LIMIT $4", ct, actorId,
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)cargoId ?? DBNull.Value },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)after ?? DBNull.Value }, limit);

    public async Task<ImmutableArray<Guid>> DueAsync(int limit, CancellationToken ct)
    {
        await using var command = Command("SELECT id FROM orders.transport_applications WHERE state='Pending' AND expires_at <= clock_timestamp() ORDER BY expires_at,id LIMIT $1", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = ImmutableArray.CreateBuilder<Guid>();
        while (await reader.ReadAsync(ct)) result.Add(reader.GetGuid(0));
        return result.ToImmutable();
    }

    public async Task SaveAsync(ApplicationRecord item, long? expectedVersion, Guid? actorId, DateTimeOffset now, CancellationToken ct)
    {
        scope.RequireTransaction();
        if (expectedVersion is null)
        {
            var terms = item.Terms;
            await using var insert = Command("""
                INSERT INTO orders.transport_applications
                (id,version,cargo_id,trip_id,driver_id,shipper_id,recommendation_id,cargo_version,state,created_at,expires_at,
                 submitted,eligibility,primary_calculation_id,primary_submitted)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13::jsonb,$14,$15)
                """, item.Id, item.Version, terms.CargoId, NullableId(item.TripId), terms.DriverId, terms.ShipperId,
                NullableId(item.Submitted?.Id), item.CargoVersion, item.State.ToString(), item.CreatedAt, item.ExpiresAt,
                Snapshot(item.Submitted), JsonSerializer.Serialize(item.Eligibility, WireJson.Options),
                NullableId(item.Primary?.Id), Snapshot(item.Primary));
            try { await insert.ExecuteNonQueryAsync(ct); }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            { throw new ContractFailure(ErrorCodes.StateConflict, item.Id); }
        }
        else
        {
            // The immutable recommendation and eligibility snapshot are never updated.
            await using var update = Command("""
                UPDATE orders.transport_applications SET version=$3,state=$4,order_id=$5,reason=$6,trip_id=$7
                WHERE id=$1 AND version=$2 AND state='Pending'
                """, item.Id, expectedVersion.Value, item.Version, item.State.ToString(),
                new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)item.OrderId ?? DBNull.Value },
                new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)item.Reason ?? DBNull.Value },
                NullableId(item.TripId));
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new ContractFailure(ErrorCodes.StaleVersion, item.Id);
        }
        await using var history = Command("""
            INSERT INTO orders.application_history (application_id,version,state,occurred_at,actor_id,reason)
            VALUES ($1,$2,$3,$4,$5,$6)
            """, item.Id, item.Version, item.State.ToString(), now,
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)actorId ?? DBNull.Value },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)item.Reason ?? DBNull.Value });
        await history.ExecuteNonQueryAsync(ct);
    }

    public async Task InsertOrderAsync(OrderRecord item, Guid actorId, CancellationToken ct)
    {
        scope.RequireTransaction();
        await using var insert = Command("""
            INSERT INTO orders.orders (id,application_id,cargo_id,trip_id,driver_id,shipper_id,version,state,confirmed_at,snapshot)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10::jsonb)
            """, item.Id, item.ApplicationId, item.CargoId, item.TripId, item.DriverId, item.ShipperId, item.Version,
            item.State.ToString(), item.ConfirmedAt, JsonSerializer.Serialize(item, WireJson.Options));
        try { await insert.ExecuteNonQueryAsync(ct); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        { throw new ContractFailure(ErrorCodes.StateConflict, item.CargoId); }
        await using var history = Command("INSERT INTO orders.order_history (order_id,version,state,occurred_at,actor_id) VALUES ($1,$2,$3,$4,$5)",
            item.Id, item.Version, item.State.ToString(), item.ConfirmedAt, actorId);
        await history.ExecuteNonQueryAsync(ct);
    }

    private NpgsqlCommand Command(string sql, params object[] parameters)
    {
        var command = scope.CreateCommand(sql);
        foreach (var value in parameters) command.Parameters.Add(value is NpgsqlParameter parameter ? parameter : new NpgsqlParameter { Value = value });
        return command;
    }

    private static NpgsqlParameter NullableId(Guid? id) =>
        new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)id ?? DBNull.Value };

    private static NpgsqlParameter Snapshot<T>(T? value) where T : class =>
        new() { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = value is null ? DBNull.Value : JsonSerializer.Serialize(value, WireJson.Options) };

    private async Task<ImmutableArray<ApplicationRecord>> ReadAsync(string sql, CancellationToken ct, params object[] parameters)
    {
        await using var command = Command(sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = ImmutableArray.CreateBuilder<ApplicationRecord>();
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetGuid(0), reader.GetInt64(1),
            Enum.Parse<ApplicationState>(reader.GetString(2)), reader.IsDBNull(3) ? null :
                JsonSerializer.Deserialize<RecommendationSnapshot>(reader.GetString(3), WireJson.Options)!,
            JsonSerializer.Deserialize<DocumentEligibility>(reader.GetString(4), WireJson.Options)!, reader.GetFieldValue<DateTimeOffset>(5),
            reader.GetFieldValue<DateTimeOffset>(6), reader.IsDBNull(7) ? null : reader.GetGuid(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null :
                JsonSerializer.Deserialize<PrimaryCargoCalculation>(reader.GetString(9), WireJson.Options)!,
            reader.IsDBNull(9) || reader.IsDBNull(10) ? null : reader.GetGuid(10)));
        return result.ToImmutable();
    }
}
