using System.Text.Json;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

public sealed record JobView(Guid Id, Guid TripId, long Version, string State, string? Reason,
    int Processed, Dictionary<string, int> Rejected);

public sealed class MatchingAccess(IActorReader actors, ITripSnapshotReader trips, IVehicleReadService vehicles,
    IDocumentReader documents)
{
    public async Task DriverAsync(Guid id, CancellationToken ct)
    {
        if (await actors.GetAsync(id, ReadMode.Snapshot, ct) is not { Enabled: true, EmailConfirmed: true } actor ||
            actor.Id != id || !actor.Roles.Contains(BusinessRole.Driver)) throw new ContractFailure(ErrorCodes.Forbidden);
    }

    public async Task<(TripSnapshot Trip, VehicleSpecSnapshot Vehicle)> InputsAsync(Guid driver, Guid tripId,
        CancellationToken ct)
    {
        await DriverAsync(driver, ct);
        if (await trips.GetAsync(tripId, ReadMode.Snapshot, ct) is not { } trip || trip.Id != tripId || trip.DriverId != driver)
            throw new ContractFailure(ErrorCodes.NotFound);
        if (await vehicles.GetAsync(trip.VehicleId, ReadMode.Snapshot, ct) is not { Active: true } vehicle ||
            vehicle.Id != trip.VehicleId || vehicle.DriverId != driver || trip.State is not (TripState.Active or TripState.Planned))
            throw new ContractFailure(ErrorCodes.StateConflict);
        // The Trips reader validates its bound vehicle version. Re-read after Fleet so a
        // concurrent replan/revision cannot combine two independently valid snapshots.
        if (await trips.GetAsync(tripId, ReadMode.Snapshot, ct) is not { } checkedTrip || checkedTrip.Version != trip.Version)
            throw new ContractFailure(ErrorCodes.StaleVersion);
        await RequireEligibilityAsync(driver, vehicle.Id, ct);
        return (trip, vehicle);
    }

    public async Task RequireEligibilityAsync(Guid driver, Guid vehicleId, CancellationToken ct)
    {
        var eligibility = await documents.GetEligibilityAsync(driver, vehicleId, ReadMode.Snapshot, ct);
        if (eligibility is not { DriverDocumentVersion: > 0, VehicleDocumentVersion: > 0 } ||
            eligibility.DriverDocumentId == Guid.Empty || eligibility.VehicleDocumentId == Guid.Empty ||
            eligibility.DriverDocumentId == eligibility.VehicleDocumentId)
            throw new ContractFailure(ErrorCodes.Forbidden);
    }
}

public sealed class MatchingJobs(NpgsqlDataSource db, MatchingAccess access, IMatchingOutbox outbox)
    : IRecommendationReader
{
    internal const string Columns = "id,trip_id,version,state,reason,processed,rejected";
    internal static JobView Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetInt64(2),
        r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5),
        JsonSerializer.Deserialize<Dictionary<string, int>>(r.GetString(6))!);

    public async Task<JobView> CommandAsync(Guid driver, Guid target, string action, string key, string versionHeader,
        Func<long, Error?> checkVersion, CancellationToken ct)
    {
        await access.DriverAsync(driver, ct);
        if (key.Length is < 1 or > 128 || key.Any(c => c is < '!' or > '~' or ','))
            throw new ContractFailure(ErrorCodes.BadRequest);
        var request = WireJson.Sha256(new { target, action, versionHeader });
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@lock,0))";
        Sql.Bind(command, ("lock", driver.ToString("D") + key), ("driver", driver), ("key", key));
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "SELECT request,response FROM matching.command_results WHERE driver_id=@driver AND key=@key";
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) != request) throw new ContractFailure(ErrorCodes.StateConflict);
                return JsonSerializer.Deserialize<JobView>(reader.GetString(1), WireJson.Options)!;
            }
        }
        var id = action == "start" ? Guid.CreateVersion7() : target;
        Sql.Bind(command, ("id", id));
        if (action == "start")
        {
            var (trip, vehicle) = await access.InputsAsync(driver, target, ct);
            Sql.Bind(command, ("trip", trip.Id), ("tv", trip.Version), ("vehicle", vehicle.Id), ("vv", vehicle.Version));
            command.CommandText = """
                INSERT INTO matching.jobs(id,driver_id,trip_id,trip_version,vehicle_id,vehicle_version)
                VALUES (@id,@driver,@trip,@tv,@vehicle,@vv)
                """;
        }
        else
        {
            command.CommandText = $"SELECT {Columns},trip_version,vehicle_version FROM matching.jobs WHERE id=@id AND driver_id=@driver FOR UPDATE";
            JobView existing;
            long tripVersion, vehicleVersion;
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) throw new ContractFailure(ErrorCodes.NotFound);
                existing = Read(reader);
                tripVersion = reader.GetInt64(7);
                vehicleVersion = reader.GetInt64(8);
            }
            if (checkVersion(existing.Version) is { } error) throw new ContractFailure(error.Code);
            if (action == "continue" && existing.State == "Partial")
            {
                var (trip, vehicle) = await access.InputsAsync(driver, existing.TripId, ct);
                if (trip.Version != tripVersion || vehicle.Version != vehicleVersion)
                    throw new ContractFailure(ErrorCodes.StaleVersion);
            }
            else if (action != "cancel" || existing.State is not ("Queued" or "Running" or "Partial"))
                throw new ContractFailure(ErrorCodes.StateConflict);
            command.CommandText = "UPDATE matching.jobs SET state=@state,version=version+1,reason=NULL,lease=NULL,lease_until=NULL WHERE id=@id";
            Sql.Bind(command, ("state", action == "cancel" ? "Cancelled" : "Queued"));
        }
        command.CommandText += " RETURNING " + Columns;
        JobView result;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            result = Read(reader);
        }
        if (action != "cancel") await outbox.AppendAsync(new(id), tx, ct);
        command.CommandText = "INSERT INTO matching.command_results VALUES (@driver,@key,@request,@response::jsonb)";
        Sql.Bind(command, ("request", request), ("response", JsonSerializer.Serialize(result, WireJson.Options)));
        await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<JobView> JobAsync(Guid id, Guid driver, CancellationToken ct)
    {
        await access.DriverAsync(driver, ct);
        await using var cmd = db.CreateCommand($"SELECT {Columns} FROM matching.jobs WHERE id=@id AND driver_id=@driver");
        Sql.Bind(cmd, ("id", id), ("driver", driver));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : throw new ContractFailure(ErrorCodes.NotFound);
    }

    public Task<RecommendationSnapshot?> GetAsync(Guid recommendationId, Guid driverId, CancellationToken ct) =>
        ReadRecommendationAsync(recommendationId, driverId, currentOnly: false, ct);

    public Task<RecommendationSnapshot?> GetCurrentAsync(Guid recommendationId, Guid driverId, CancellationToken ct) =>
        ReadRecommendationAsync(recommendationId, driverId, currentOnly: true, ct);

    private async Task<RecommendationSnapshot?> ReadRecommendationAsync(Guid recommendationId, Guid driverId,
        bool currentOnly, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT r.snapshot FROM matching.recommendations r JOIN matching.jobs j ON j.id=r.job_id
            WHERE r.id=@id AND j.driver_id=@driver AND (NOT @current OR NOT j.inputs_invalidated)
            """);
        Sql.Bind(cmd, ("id", recommendationId), ("driver", driverId), ("current", currentOnly));
        return await cmd.ExecuteScalarAsync(ct) is string json
            ? JsonSerializer.Deserialize<RecommendationSnapshot>(json, WireJson.Options) : null;
    }

    public async Task<List<RecommendationSummary>> PageAsync(Guid job, Guid driver, Guid? after,
        int limit, CancellationToken ct)
    {
        await JobAsync(job, driver, ct);
        if (limit is < 1 or > 100) throw new ContractFailure(ErrorCodes.BadRequest);
        await using var cmd = db.CreateCommand("""
            SELECT summary FROM matching.recommendations r WHERE job_id=@job AND
              EXISTS (SELECT 1 FROM matching.jobs j WHERE j.id=r.job_id AND NOT j.inputs_invalidated) AND
              (@after::uuid IS NULL OR (profit IS NULL,COALESCE(-profit,0),extra_seconds,extra_meters,cargo_id,id) >
              (SELECT profit IS NULL,COALESCE(-profit,0),extra_seconds,extra_meters,cargo_id,id
               FROM matching.recommendations WHERE job_id=@job AND id=@after))
            ORDER BY profit DESC NULLS LAST,extra_seconds,extra_meters,cargo_id,id LIMIT @limit
            """);
        Sql.Bind(cmd, ("job", job), ("after", after), ("limit", limit + 1));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        List<RecommendationSummary> page = [];
        while (await reader.ReadAsync(ct))
            page.Add(JsonSerializer.Deserialize<RecommendationSummary>(reader.GetString(0), WireJson.Options)!);
        return page;
    }
}
