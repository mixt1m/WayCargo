using System.Text.Json;

using Npgsql;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

internal sealed class PostgresPrimaryCargo(NpgsqlDataSource db) : IPrimaryCargoStore
{
    public Task<StoredPrimaryCargo?> GetByIdAsync(Guid driver, Guid id, CancellationToken ct) =>
        ReadAsync(driver, id, null, ct);

    public Task<StoredPrimaryCargo?> GetByKeyAsync(Guid driver, string key, CancellationToken ct) =>
        ReadAsync(driver, null, key, ct);

    private async Task<StoredPrimaryCargo?> ReadAsync(Guid driver, Guid? id, string? key, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT request_hash, snapshot FROM matching.primary_cargo_calculations
            WHERE driver_id = @driver AND (id = @id::uuid OR idempotency_key = @key::text)
            """);
        Sql.Bind(cmd, ("driver", driver), ("id", id), ("key", key));
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(row.GetString(0), JsonSerializer.Deserialize<PrimaryCargoCalculation>(row.GetString(1), WireJson.Options)!);
    }

    public async Task<bool> TrySaveAsync(Guid driver, string key, StoredPrimaryCargo stored, CancellationToken ct)
    {
        var result = stored.Calculation;
        await using var cmd = db.CreateCommand("""
            INSERT INTO matching.primary_cargo_calculations(id, driver_id, idempotency_key, request_hash, valid_until, snapshot)
            VALUES (@id, @driver, @key, @hash, @until, @snapshot::jsonb)
            ON CONFLICT (driver_id, idempotency_key) DO NOTHING
            """);
        Sql.Bind(cmd, ("id", result.Id), ("driver", driver), ("key", key), ("hash", stored.RequestHash),
            ("until", result.ValidUntil), ("snapshot", JsonSerializer.Serialize(result, WireJson.Options)));
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }
}
