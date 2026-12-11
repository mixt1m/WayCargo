using Npgsql;

namespace WayCargo.Matching.Infrastructure;

public sealed class RecommendationInvalidation
{
    public Task InvalidateVehicleAsync(Guid vehicleId, Guid driverId, long version, NpgsqlTransaction transaction,
        CancellationToken ct) => ApplyAsync("vehicle_id", "vehicle_version", vehicleId, driverId, version, transaction, ct);

    public Task InvalidateTripAsync(Guid tripId, Guid driverId, long version, NpgsqlTransaction transaction,
        CancellationToken ct) => ApplyAsync("trip_id", "trip_version", tripId, driverId, version, transaction, ct);

    private static async Task ApplyAsync(string idColumn, string versionColumn, Guid id, Guid driverId, long version,
        NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE matching.jobs
            SET inputs_invalidated=true, version=version+1,
                state=CASE WHEN state IN ('Queued','Running','Partial') THEN 'Failed' ELSE state END,
                reason=CASE WHEN state IN ('Queued','Running','Partial') THEN 'StaleVersion' ELSE reason END,
                lease=NULL, lease_until=NULL
            WHERE {idColumn}=@id AND {versionColumn}<@version AND driver_id=@driver AND NOT inputs_invalidated
            """;
        Sql.Bind(command, ("id", id), ("version", version), ("driver", driverId));
        await command.ExecuteNonQueryAsync(ct);
    }
}
