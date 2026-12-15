using System.Diagnostics;
using System.Text.Json;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

public sealed record JobView(Guid Id, Guid TripId, long Version, string State, string? Reason,
    int Processed, Dictionary<string, int> Rejected);

public sealed class MatchingJobs(NpgsqlDataSource db, MatchingAccess access, IMatchingOutbox outbox, ICargoReadService cargos)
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
            command.CommandText = $$"""
                SELECT {{Columns}},trip_version,vehicle_version,(settings #>> '{budget,radiusMeters}')::double precision
                FROM matching.jobs WHERE id=@id AND driver_id=@driver FOR UPDATE
                """;
            JobView existing;
            long tripVersion, vehicleVersion;
            double? legacyRadius;
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) throw new ContractFailure(ErrorCodes.NotFound);
                existing = Read(reader);
                tripVersion = reader.GetInt64(7);
                vehicleVersion = reader.GetInt64(8);
                legacyRadius = reader.IsDBNull(9) ? null : reader.GetDouble(9);
            }
            if (checkVersion(existing.Version) is { } error) throw new ContractFailure(error.Code);
            if (action == "continue" && existing is
                { State: "Partial", Reason: not (InsertionSearch.VariantBudget or InsertionSearch.PackingBudget or
                    InsertionSearch.RouteStopLimit or ComputeHandler.CandidateDeadline or ComputeHandler.DeadlineWithoutProgress) })
            {
                var (trip, vehicle) = await access.InputsAsync(driver, existing.TripId, ct);
                if (trip.Version != tripVersion || vehicle.Version != vehicleVersion ||
                    legacyRadius is { } radius && radius != trip.SearchRadiusMeters)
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
        await using var cmd = db.CreateCommand($$"""
            SELECT {{Columns}},trip_version,vehicle_version,inputs_invalidated,
              (settings #>> '{budget,radiusMeters}')::double precision
            FROM matching.jobs WHERE id=@id AND driver_id=@driver
            """);
        Sql.Bind(cmd, ("id", id), ("driver", driver));
        JobView job;
        long tripVersion, vehicleVersion;
        bool invalidated;
        double? legacyRadius;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new ContractFailure(ErrorCodes.NotFound);
            job = Read(reader);
            tripVersion = reader.GetInt64(7);
            vehicleVersion = reader.GetInt64(8);
            invalidated = reader.GetBoolean(9);
            legacyRadius = reader.IsDBNull(10) ? null : reader.GetDouble(10);
        }

        if (invalidated || !await access.IsCurrentAsync(driver, job.TripId, tripVersion, vehicleVersion, legacyRadius, ct))
            return job with { State = job.State == "Cancelled" ? job.State : "Failed", Reason = ErrorCodes.StaleVersion };
        return job;
    }

    public async Task<RecommendationSnapshot?> GetAsync(Guid recommendationId, Guid driverId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT r.snapshot - 'activeRoutes',(j.settings #>> '{budget,radiusMeters}')::double precision
            FROM matching.recommendations r LEFT JOIN matching.jobs j ON j.id=r.job_id
            WHERE r.id=@id AND (j.driver_id=@driver OR r.manual_driver_id=@driver)
            """);
        Sql.Bind(cmd, ("id", recommendationId), ("driver", driverId));
        RecommendationSnapshot recommendation;
        double? legacyRadius;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            recommendation = JsonSerializer.Deserialize<RecommendationSnapshot>(reader.GetString(0), WireJson.Options)!;
            legacyRadius = reader.IsDBNull(1) ? null : reader.GetDouble(1);
        }

        // Existing submissions carry their own snapshot. An old corridor in job settings must still be checked
        // on new submissions, in addition to the version check Orders performs under its locks.
        if (legacyRadius.HasValue &&
            !await access.IsCurrentAsync(driverId, recommendation.Terms.TripId,
                recommendation.Inputs.TripVersion, recommendation.Inputs.VehicleVersion, legacyRadius, ct))
            throw new ContractFailure(ErrorCodes.StaleVersion, recommendationId);
        return recommendation;
    }

    public async Task<(RecommendationSnapshot Snapshot, TripSnapshot Trip, ActiveRouteComparison? ActiveRoutes)?>
        GetCurrentAsync(Guid jobId, Guid recommendationId, Guid driverId, CancellationToken ct)
    {
        await access.DriverAsync(driverId, ct);
        const string current = """
            FROM matching.recommendations r JOIN matching.jobs j ON j.id=r.job_id
            WHERE r.id=@id AND j.id=@job AND j.driver_id=@driver AND NOT j.inputs_invalidated
              AND r.valid_until > statement_timestamp()
            """;
        await using var cmd = db.CreateCommand("""
            SELECT r.snapshot - 'activeRoutes', (j.settings #>> '{budget,radiusMeters}')::double precision,
              r.snapshot->'activeRoutes'

            """ + current);
        Sql.Bind(cmd, ("id", recommendationId), ("job", jobId), ("driver", driverId));
        RecommendationSnapshot recommendation;
        double? legacyRadius;
        ActiveRouteComparison? activeRoutes;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            recommendation = JsonSerializer.Deserialize<RecommendationSnapshot>(reader.GetString(0), WireJson.Options)!;
            legacyRadius = reader.IsDBNull(1) ? null : reader.GetDouble(1);
            activeRoutes = reader.IsDBNull(2) ? null :
                JsonSerializer.Deserialize<ActiveRouteComparison>(reader.GetString(2), WireJson.Options);
        }

        var (terms, inputs) = (recommendation.Terms, recommendation.Inputs);
        TripSnapshot trip;
        VehicleSpecSnapshot vehicle;
        try { (trip, vehicle) = await access.InputsAsync(driverId, terms.TripId, ct); }
        catch (ContractFailure e) when (e.Code is ErrorCodes.StaleVersion or ErrorCodes.StateConflict) { return null; }
        if (trip.Version != inputs.TripVersion || vehicle.Id != terms.VehicleId || vehicle.Version != inputs.VehicleVersion ||
            legacyRadius.HasValue && legacyRadius != trip.SearchRadiusMeters ||
            !trip.PreservesOriginalFinish(recommendation.ProposedRoute))
            return null;

        var published = await cargos.GetPublishedAsync([terms.CargoId], ct);
        if (published.Length != 1 || published[0].Id != terms.CargoId ||
            published[0].State != CargoState.Published || published[0].Version != inputs.CargoVersion)
            return null;

        // Expiry or input invalidation may have occurred during the authoritative reads.
        cmd.CommandText = "SELECT EXISTS(SELECT 1 " + current + ")";
        return await cmd.ExecuteScalarAsync(ct) is true ? (recommendation, trip, activeRoutes) : null;
    }

    public async Task<(List<RecommendationSummary> Items, int TotalCount)> PageAsync(Guid job, Guid driver, Guid? after,
        int limit, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (limit is < 1 or > 100) throw new ContractFailure(ErrorCodes.BadRequest);
        var view = await JobAsync(job, driver, ct);
        if (view.Reason == ErrorCodes.StaleVersion) return ([], 0);
        var (trip, _) = await access.InputsAsync(driver, view.TripId, ct);

        const int batchSize = 100;
        // Walk the same rank for the total and page. Anchors remain usable after a recommendation expires.
        await using var cmd = db.CreateCommand("""
            SELECT r.id,r.cargo_id,r.cargo_version, @after::uuid IS NULL OR
              (r.profit IS NULL,COALESCE(-r.profit,0),r.extra_seconds,r.extra_meters,r.cargo_id,r.id) >
              (SELECT profit IS NULL,COALESCE(-profit,0),extra_seconds,extra_meters,cargo_id,id
               FROM matching.recommendations WHERE job_id=@job AND id=@after)
            FROM matching.recommendations r JOIN matching.jobs j ON j.id=r.job_id
            WHERE r.job_id=@job AND NOT j.inputs_invalidated AND r.valid_until > statement_timestamp() AND
              (NOT @independent OR
                (NOT @requiresWaypoint AND NOT jsonb_exists(r.snapshot, 'finishChange')) OR
                r.snapshot->'proposedRoute'->'stops' @> jsonb_build_array(
                  jsonb_build_object('stop', jsonb_build_object('id', @trip::text, 'kind', 'Waypoint')))) AND
              (@scan::uuid IS NULL OR (r.profit IS NULL,COALESCE(-r.profit,0),r.extra_seconds,r.extra_meters,r.cargo_id,r.id) >
              (SELECT profit IS NULL,COALESCE(-profit,0),extra_seconds,extra_meters,cargo_id,id
               FROM matching.recommendations WHERE job_id=@job AND id=@scan))
            ORDER BY r.profit DESC NULLS LAST,r.extra_seconds,r.extra_meters,r.cargo_id,r.id LIMIT @batchSize
            """);
        Sql.Bind(cmd, ("job", job), ("after", after), ("scan", null), ("batchSize", batchSize));
        Sql.Bind(cmd, ("independent", trip.OriginalFinish is not null), ("trip", trip.Id),
            ("requiresWaypoint", trip.RequiresOriginalFinish(trip.CurrentRoute.Stops[^1].Stop.Visit.Place.Location)));
        List<Guid> pageIds = [];
        var total = 0;
        List<(Guid Id, Guid CargoId, long CargoVersion, bool After)> batch = new(batchSize);
        do
        {
            batch.Clear();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                    batch.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2),
                        !reader.IsDBNull(3) && reader.GetBoolean(3)));
            }
            if (batch.Count == 0) break;
            var published = await cargos.GetPublishedVersionsAsync([.. batch.Select(item => item.CargoId).Distinct()], ct);
            foreach (var (id, cargoId, version, isAfter) in batch)
            {
                if (!published.TryGetValue(cargoId, out var currentVersion) || version != currentVersion) continue;
                total++;
                if (isAfter && pageIds.Count <= limit) pageIds.Add(id);
            }
            cmd.Parameters["scan"].Value = batch[^1].Id;
        }
        while (batch.Count == batchSize);
        List<RecommendationSummary> page = [];
        if (pageIds.Count > 0)
        {
            await using var details = db.CreateCommand("""
                SELECT r.summary FROM unnest(@ids::uuid[]) WITH ORDINALITY AS p(id, ordinal)
                JOIN matching.recommendations r ON r.id=p.id WHERE r.job_id=@job ORDER BY p.ordinal
                """);
            Sql.Bind(details, ("ids", pageIds.ToArray()), ("job", job));
            await using var reader = await details.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                page.Add(JsonSerializer.Deserialize<RecommendationSummary>(reader.GetString(0), WireJson.Options)!);
        }
        MatchingMetrics.RecordStage("recommendations", started);
        return (await JobAsync(job, driver, ct)).Reason == ErrorCodes.StaleVersion ? ([], 0) : (page, total);
    }
}
