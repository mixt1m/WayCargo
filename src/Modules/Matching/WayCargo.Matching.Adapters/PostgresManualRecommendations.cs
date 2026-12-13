using System.Text.Json;

using Npgsql;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

internal sealed class PostgresManualRecommendations(NpgsqlDataSource db) : IManualRecommendationStore
{
    public Task<StoredManualRecommendation?> GetByIdAsync(Guid driver, Guid id, CancellationToken ct) =>
        ReadAsync(driver, id, null, ct);

    public Task<StoredManualRecommendation?> GetByKeyAsync(Guid driver, string key, CancellationToken ct) =>
        ReadAsync(driver, null, key, ct);

    private async Task<StoredManualRecommendation?> ReadAsync(Guid driver, Guid? id, string? key, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT snapshot - 'activeRoutes', snapshot->'activeRoutes'
            FROM matching.recommendations WHERE manual_driver_id=@driver AND
              (id=@id::uuid OR manual_key=@key::text)
            """);
        Sql.Bind(cmd, ("driver", driver), ("id", id), ("key", key));
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(JsonSerializer.Deserialize<RecommendationSnapshot>(row.GetString(0), WireJson.Options)!,
            row.IsDBNull(1) ? null : JsonSerializer.Deserialize<ActiveRouteComparison>(row.GetString(1), WireJson.Options));
    }

    public async Task<bool> TrySaveAsync(Guid driver, string key, StoredManualRecommendation stored, CancellationToken ct)
    {
        var result = stored.Snapshot;
        await using var cmd = db.CreateCommand("""
            INSERT INTO matching.recommendations(id,manual_driver_id,manual_key,cargo_id,cargo_version,valid_until,
              profit,extra_seconds,extra_meters,snapshot,summary)
            VALUES (@id,@driver,@key,@cargo,@v,@until,@profit,@seconds,@meters,
              @json::jsonb || jsonb_strip_nulls(jsonb_build_object('activeRoutes', @routes::jsonb)),@summary::jsonb)
            ON CONFLICT (manual_driver_id,manual_key) DO NOTHING
            """);
        Sql.Bind(cmd, ("id", result.Id), ("driver", driver), ("key", key), ("cargo", result.Terms.CargoId),
            ("v", result.Inputs.CargoVersion), ("until", result.ValidUntil), ("profit", result.Economics.ExtraProfit?.Amount),
            ("seconds", result.AdditionalTotalSeconds), ("meters", result.AdditionalMeters),
            ("json", JsonSerializer.Serialize(result, WireJson.Options)),
            ("routes", stored.ActiveRoutes is null ? null : JsonSerializer.Serialize(stored.ActiveRoutes, WireJson.Options)),
            ("summary", JsonSerializer.Serialize(RecommendationSummary.From(result), WireJson.Options)));
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }
}
