using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

public sealed partial class ComputeHandler(NpgsqlDataSource db, CandidateProjection projection, MatchingAccess access,
    ICargoReadService cargos, InsertionSearch search, PassBudget budget, ILogger<ComputeHandler>? logger = null)
{
    internal const string CandidateDeadline = "CandidateDeadline";
    internal const string DeadlineWithoutProgress = "DeadlineWithoutProgress";

    public async Task HandleAsync(ComputeMatching message, CancellationToken ct)
    {
        Guid lease = Guid.CreateVersion7();
        var settings = JsonSerializer.Serialize(new { budget, search.Limits }, WireJson.Options);
        await using var claim = db.CreateCommand("""
            UPDATE matching.jobs SET state='Running',version=version+1,lease=@lease,
              lease_until=clock_timestamp()+make_interval(secs=>@seconds), settings=COALESCE(settings,@settings::jsonb)
            WHERE id=@id AND (state='Queued' OR (state='Running' AND lease_until < clock_timestamp()))
            RETURNING driver_id,trip_id,trip_version,vehicle_version,last_window,last_cargo,
              ((settings #- '{budget,radiusMeters}') - 'variantBudgetReached' - 'incompleteReason' - 'deadlineAt') = @settings::jsonb,
              (settings #>> '{budget,radiusMeters}')::double precision,
              COALESCE(settings->>'incompleteReason',
                CASE WHEN (settings->>'variantBudgetReached')::boolean THEN 'VariantBudget' END),
              settings->>'deadlineAt'
            """);
        Sql.Bind(claim, ("lease", lease), ("id", message.JobId), ("seconds", budget.DeadlineSeconds + 15), ("settings", settings));
        Guid driver, tripId;
        long tripVersion, vehicleVersion;
        CandidateKey? cursor;
        bool sameSettings;
        string? incompleteReason;
        double? legacyRadius;
        string? deadlineAt;
        await using (var r = await claim.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct))
            {
                await using var state = db.CreateCommand("SELECT state FROM matching.jobs WHERE id=@id");
                Sql.Bind(state, ("id", message.JobId));
                if (await state.ExecuteScalarAsync(ct) is "Running") throw new ContractFailure(ErrorCodes.ProviderUnavailable);
                return;
            }
            driver = r.GetGuid(0);
            tripId = r.GetGuid(1);
            tripVersion = r.GetInt64(2);
            vehicleVersion = r.GetInt64(3);
            cursor = r.IsDBNull(4) ? null : new(r.GetGuid(5), r.GetFieldValue<DateTimeOffset>(4));
            sameSettings = r.GetBoolean(6);
            legacyRadius = r.IsDBNull(7) ? null : r.GetDouble(7);
            incompleteReason = r.IsDBNull(8) ? null : r.GetString(8);
            deadlineAt = r.IsDBNull(9) ? null : r.GetString(9);
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(budget.DeadlineSeconds));
        using var computation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = computation.Token;
        using var monitorStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var monitor = MonitorLeaseAsync(message.JobId, lease, computation, monitorStop.Token);
        int processed = 0;
        (CandidateKey Key, Guid Vehicle)? interrupted = null;
        var passStarted = Stopwatch.GetTimestamp();
        try
        {
            if (!sameSettings) throw new ContractFailure(ErrorCodes.StaleVersion);
            while (true)
            {
                var (trip, vehicle) = await CurrentInputsAsync();
                var count = Math.Min(budget.BatchSize, budget.Candidates - processed);
                var sqlStarted = Stopwatch.GetTimestamp();
                List<CandidateKey> keys;
                try { keys = await projection.PageAsync(trip, vehicle, cursor, count + 1, token); }
                finally { MatchingMetrics.RecordStage("candidate_selection", sqlStarted); }
                var batch = keys.Take(count).ToArray();
                MatchingMetrics.RecordCandidates(batch.Length);
                var snapshots = batch.Length == 0 ? [] :
                    await cargos.GetPublishedAsync([.. batch.Select(k => k.Id)], token);
                var byId = snapshots.ToDictionary(c => c.Id);
                foreach (var key in batch)
                {
                    RecommendationSnapshot? result = null;
                    ActiveRouteComparison? activeRoutes = null;
                    string? rejection = null;
                    string? candidateReason = null;
                    if (byId.TryGetValue(key.Id, out var cargo) && cargo.Version != key.Version)
                        rejection = "ProjectionStale";
                    else if (cargo is not null)
                    {
                        try
                        {
                            (result, activeRoutes, candidateReason) = await search.ComputeCandidateAsync(message.JobId, Guid.CreateVersion7(), Guid.CreateVersion7(),
                                Guid.CreateVersion7(), cargo, trip, vehicle, token);
                        }
                        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                        {
                            interrupted = (key, vehicle.Id);
                            throw;
                        }
                        catch (ContractFailure e) when (e.Code is ErrorCodes.NoRoute or ErrorCodes.Expired or
                            ErrorCodes.StateConflict or ErrorCodes.NotFoundWithinBudget or ErrorCodes.NeedsManualReview or
                            ErrorCodes.ProvenInfeasible or ErrorCodes.UnsupportedProfile)
                        {
                            rejection = e.Code;
                            candidateReason = e.Reason;
                        }
                    }
                    else rejection = "UnavailableCargo";
                    if (result is not null)
                    {
                        await CurrentInputsAsync();
                    }
                    if (incompleteReason is null || candidateReason == InsertionSearch.VariantBudget &&
                        incompleteReason != CandidateDeadline)
                        incompleteReason = candidateReason;
                    if (!await CheckpointAsync(message.JobId, lease, key, vehicle.Id, result, activeRoutes,
                        rejection, incompleteReason, token))
                    {
                        await Finish("Partial", "LeaseExpired");
                        return;
                    }
                    processed++;
                    deadlineAt = null;
                    cursor = key;
                }
                if (keys.Count <= count || processed >= budget.Candidates)
                {
                    await CurrentInputsAsync();
                    if (keys.Count > count) await Finish("Partial", "CandidateBudget");
                    else if (incompleteReason is not null) await Finish("Partial", incompleteReason);
                    else await Finish("Completed", null);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            var position = interrupted is { Key: var key }
                ? string.Create(CultureInfo.InvariantCulture, $"{key.Id:D}/{key.Version}") : "between-candidates";
            if (deadlineAt is null)
                await Finish("Partial", "Deadline", position);
            else if (deadlineAt == position && interrupted is { } candidate)
            {
                if (await CheckpointAsync(message.JobId, lease, candidate.Key, candidate.Vehicle, null, null,
                    null, CandidateDeadline, ct))
                {
                    processed++;
                    await Finish("Partial", "Deadline");
                }
                else await Finish("Partial", "LeaseExpired");
            }
            else await Finish("Partial", DeadlineWithoutProgress);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && computation.IsCancellationRequested)
        {
            await Finish("Partial", "LeaseExpired");
        }
        catch (ContractFailure e)
        {
            bool retryable = e.Code is ErrorCodes.ProviderUnavailable or ErrorCodes.QuotaExceeded or ErrorCodes.InvalidProviderResponse;
            await Finish(retryable ? "Partial" : "Failed", e.Reason ?? e.Code);
        }
        finally
        {
            await monitorStop.CancelAsync();
            await monitor;
            MatchingMetrics.RecordStage("pass", passStarted);
        }

        async Task<(TripSnapshot Trip, VehicleSpecSnapshot Vehicle)> CurrentInputsAsync()
        {
            var inputs = await access.InputsAsync(driver, tripId, token);
            if (inputs.Trip.Version != tripVersion || inputs.Vehicle.Version != vehicleVersion ||
                legacyRadius is { } radius && radius != inputs.Trip.SearchRadiusMeters)
                throw new ContractFailure(ErrorCodes.StaleVersion);
            return inputs;
        }

        async Task Finish(string state, string? reason, string? deadlinePosition = null)
        {
            await using var command = db.CreateCommand("""
                UPDATE matching.jobs SET state=@state,reason=@reason,version=version+1,lease=NULL,lease_until=NULL,
                  settings=CASE WHEN @deadline::text IS NULL THEN settings
                    ELSE jsonb_set(settings,'{deadlineAt}',to_jsonb(@deadline::text)) END
                WHERE id=@id AND lease=@lease
                """);
            Sql.Bind(command, ("state", state), ("reason", reason), ("id", message.JobId), ("lease", lease),
                ("deadline", deadlinePosition));
            if (await command.ExecuteNonQueryAsync(ct) == 1)
            {
                MatchingMetrics.RecordPass(state, reason);
                if (logger is not null) LogPass(logger, state == "Partial" ? LogLevel.Warning : LogLevel.Information,
                    message.JobId, tripId, state, reason, processed,
                    Stopwatch.GetElapsedTime(passStarted).TotalMilliseconds);
            }
        }
    }

    private async Task MonitorLeaseAsync(Guid job, Guid lease, CancellationTokenSource computation, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            await using var cmd = db.CreateCommand(
                "SELECT EXISTS(SELECT FROM matching.jobs WHERE id=@job AND lease=@lease AND lease_until > clock_timestamp())");
            Sql.Bind(cmd, ("job", job), ("lease", lease));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (await cmd.ExecuteScalarAsync(ct) is true) continue;
                await computation.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<bool> CheckpointAsync(Guid job, Guid lease, CandidateKey cursor, Guid vehicle, RecommendationSnapshot? result,
        ActiveRouteComparison? activeRoutes, string? rejection, string? incompleteReason, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE matching.jobs SET last_window=@window,last_cargo=@cargo,processed=processed+1,version=version+1,
              vehicle_id=COALESCE(vehicle_id,@vehicle),
              settings=(CASE WHEN @incomplete::text IS NULL THEN settings
                ELSE jsonb_set(settings,'{incompleteReason}',to_jsonb(@incomplete::text)) END) - 'deadlineAt',
              rejected=CASE WHEN @reason::text IS NULL THEN rejected ELSE
                jsonb_set(rejected,ARRAY[@reason],to_jsonb(COALESCE((rejected->>@reason)::int,0)+1)) END
            WHERE id=@job AND lease=@lease AND lease_until > clock_timestamp()
            """;
        Sql.Bind(command, ("window", cursor.WindowEnd), ("cargo", cursor.Id), ("job", job), ("lease", lease),
            ("reason", rejection), ("vehicle", vehicle), ("incomplete", incompleteReason));
        if (await command.ExecuteNonQueryAsync(ct) == 0) return false;
        if (result is not null)
        {
            command.CommandText = """
                INSERT INTO matching.recommendations(id,job_id,cargo_id,cargo_version,valid_until,profit,
                  extra_seconds,extra_meters,snapshot,summary)
                  VALUES (@id,@job,@cargo,@v,@until,@profit,@seconds,@meters,
                    @json::jsonb || jsonb_strip_nulls(jsonb_build_object('activeRoutes', @routes::jsonb)),@summary::jsonb)
                ON CONFLICT(job_id,cargo_id,cargo_version) DO NOTHING
                """;
            Sql.Bind(command, ("id", result.Id), ("v", result.Inputs.CargoVersion), ("until", result.ValidUntil),
                ("summary", JsonSerializer.Serialize(RecommendationSummary.From(result), WireJson.Options)),
                ("profit", result.Economics.ExtraProfit?.Amount), ("seconds", result.AdditionalTotalSeconds),
                ("routes", activeRoutes is null ? null : JsonSerializer.Serialize(activeRoutes, WireJson.Options)),
                ("meters", result.AdditionalMeters), ("json", JsonSerializer.Serialize(result, WireJson.Options)));
            await command.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        MatchingMetrics.RecordCheckpoint();
        if (logger is not null) LogCheckpoint(logger, job, result is not null, rejection, incompleteReason);
        return true;
    }

    [LoggerMessage(Message = "Matching job {JobId} for trip {TripId} ended the pass with {State} ({Reason}); {Processed} checkpoints in {ElapsedMs} ms.")]
    private static partial void LogPass(ILogger logger, LogLevel level, Guid jobId, Guid tripId, string state, string? reason,
        int processed, double elapsedMs);

    [LoggerMessage(LogLevel.Debug, "Matching job {JobId} saved a checkpoint. Recommendation: {Recommended}; rejection: {Rejection}; incomplete: {IncompleteReason}.")]
    private static partial void LogCheckpoint(ILogger logger, Guid jobId, bool recommended, string? rejection, string? incompleteReason);
}
