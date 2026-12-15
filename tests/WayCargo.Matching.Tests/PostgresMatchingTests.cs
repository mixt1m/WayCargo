using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Matching.Infrastructure;
using WayCargo.Matching.Presentation;
using WayCargo.Packing.Application;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Tests;

public sealed class MatchingPostgresFactAttribute : FactAttribute
{
    public MatchingPostgresFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("WAYCARGO_MATCHING_TEST_POSTGRES") is null)
            Skip = "Set WAYCARGO_MATCHING_TEST_POSTGRES to a dedicated PostGIS test database.";
    }
}

public sealed class PostgresMatchingTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class DetourMap(CargoSnapshot cargo) : IRoutingProvider
    {
        public int Calls { get; private set; }
        public Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(SearchTests.Map.Result(request.Stops) with
            {
                Lines = [[request.Stops[0], cargo.Pickup.Place.Location, cargo.Delivery.Place.Location, request.Stops[^1]]]
            });
        }
        public Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest request, CancellationToken ct) =>
            throw new InvalidOperationException();
    }

    [MatchingPostgresFact]
    public async Task ProjectionCommandsLeaseResultsAndCancellationUseIndependentConnections()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("WAYCARGO_MATCHING_TEST_POSTGRES")!);
        await using var context = new MatchingDbContext(new DbContextOptionsBuilder<MatchingDbContext>().UseNpgsql(db,
            o => o.MigrationsHistoryTable("__ef_migrations", "matching")).Options);
        await context.Database.MigrateAsync();
        var ports = new Ports();
        await using (var setup = db.CreateCommand("CREATE TABLE IF NOT EXISTS public.test_outbox(job_id uuid NOT NULL)"))
            await setup.ExecuteNonQueryAsync();
        var access = new MatchingAccess(ports, ports, ports, ports);
        var jobs = new MatchingJobs(db, access, ports, ports);
        var index = new CandidateProjection(db, ports, new SearchTests.Map());
        var map = new BlockingMap();
        var search = new InsertionSearch(map, new ExtremePointsStrategy(), new LoadPlanVerifier(),
            new SearchTests.Hash(), TimeProvider.System, new());
        var handler = new ComputeHandler(db, index, access, ports, search, new(1, 1));
        var driver = ports.Trip.DriverId;

        // Distinct spatial region/cargo IDs per test run are unnecessary in a dedicated database.
        await using (var reset = db.CreateCommand("TRUNCATE matching.cargo_candidates"))
            await reset.ExecuteNonQueryAsync();
        foreach (var c in ports.Cargos.Values) await Project(c, 1, CargoState.Published);
        await Project(ports.Cargos[SearchTests.Id(14)], 2, CargoState.Cancelled);
        await Project(ports.Cargos[SearchTests.Id(14)], 1, CargoState.Published);
        var keys = await index.PageAsync(ports.Trip, SearchTests.Vehicle, null, 10, default);
        Assert.Equal([SearchTests.Id(10), SearchTests.Id(11)], keys.Select(k => k.Id));
        var oldTrip = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(ports.Trip, WireJson.Options))!.AsObject();
        oldTrip.Remove("searchRadiusMeters");
        var restored = oldTrip.Deserialize<TripSnapshot>(WireJson.Options)!;
        Assert.Equal(25_000, restored.SearchRadiusMeters);
        Assert.Equal(keys, await index.PageAsync(restored, SearchTests.Vehicle, null, 10, default));
        await CheckRadiusAsync();

        var detourCargo = ports.Cargos[SearchTests.Id(10)];
        var detourMap = new DetourMap(detourCargo);
        var activeIndex = new CandidateProjection(db, ports, detourMap);
        var activeTrip = ports.Trip with { State = TripState.Active, Version = 2, SearchRadiusMeters = 1000,
            OriginForCalculation = new(54, 36),
            CurrentRoute = ports.Trip.CurrentRoute with { Stops = ports.Trip.CurrentRoute.Stops.SetItem(0,
                ports.Trip.CurrentRoute.Stops[0] with { Stop = ports.Trip.CurrentRoute.Stops[0].Stop with
                    { State = StopState.Completed, ActualAt = SearchTests.Start } }) } };
        // Both candidate endpoints lie on the road detour, away from the straight chord to the old line.
        var detourKeys = await activeIndex.PageAsync(activeTrip, SearchTests.Vehicle, null, 10, default);
        Assert.Contains(detourKeys, k => k.Id == detourCargo.Id);
        await activeIndex.PageAsync(activeTrip, SearchTests.Vehicle, null, 10, default);
        Assert.Equal(1, detourMap.Calls);
        await activeIndex.PageAsync(activeTrip with { Version = 3 }, SearchTests.Vehicle, null, 10, default);
        Assert.Equal(2, detourMap.Calls);

        var movedEnd = activeTrip.CurrentRoute.Stops[^1] with
        {
            Stop = activeTrip.CurrentRoute.Stops[^1].Stop with
            {
                Visit = activeTrip.CurrentRoute.Stops[^1].Stop.Visit with
                {
                    Place = activeTrip.CurrentRoute.Stops[^1].Stop.Visit.Place with { Location = activeTrip.OriginForCalculation }
                }
            }
        };
        var atFinish = activeTrip with
        {
            Version = 4,
            CurrentRoute = activeTrip.CurrentRoute with
            {
                Stops = activeTrip.CurrentRoute.Stops.SetItem(1, movedEnd),
                Route = activeTrip.CurrentRoute.Route with { Legs = [new(0, 0)] }
            }
        };
        await activeIndex.PageAsync(atFinish, SearchTests.Vehicle, null, 10, default);
        Assert.Equal(2, detourMap.Calls);

        var commandKey = Guid.NewGuid().ToString();
        Task<JobView> Start() => jobs.CommandAsync(driver, ports.Trip.Id, "start", commandKey, "", _ => null, default);
        ports.Eligible = false;
        Assert.Equal(ErrorCodes.Forbidden, (await Assert.ThrowsAsync<ContractFailure>(Start)).Code);
        ports.Eligible = true;
        ports.FailOutbox = true;
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        Assert.Equal(ErrorCodes.NotFound, (await Assert.ThrowsAsync<ContractFailure>(
            () => jobs.JobAsync(ports.LastPublishedJob, driver, default))).Code);
        ports.FailOutbox = false;
        var starts = await Task.WhenAll(Start(), Start());
        Assert.Equal(starts[0].Id, starts[1].Id);
        Guid job = starts[0].Id;
        await using (var count = db.CreateCommand("SELECT COUNT(*) FROM public.test_outbox WHERE job_id=@job"))
        {
            count.Parameters.AddWithValue("job", job);
            Assert.Equal(1L, await count.ExecuteScalarAsync());
        }

        map.Block();
        var running = handler.HandleAsync(new(job), default);
        await map.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ErrorCodes.ProviderUnavailable, (await Assert.ThrowsAsync<ContractFailure>(
            () => handler.HandleAsync(new(job), default))).Code);
        map.Resume();
        await running;
        var partial = await jobs.JobAsync(job, driver, default);
        Assert.Equal("Partial", partial.State);
        Assert.Equal(1, partial.Processed);
        await SetLegacyRadiusAsync(25_000);
        ports.Trip = ports.Trip with { Version = 2, SearchRadiusMeters = 100_000 };
        Assert.Equal(ErrorCodes.StaleVersion, (await Assert.ThrowsAsync<ContractFailure>(() => Continue(partial))).Code);
        ports.Trip = ports.Trip with { Version = 1, SearchRadiusMeters = 25_000 };
        await Continue(partial);
        // A dead worker lost its connection after claiming and before publishing a result.
        await using (var abandon = db.CreateCommand("""
            UPDATE matching.jobs SET state='Running',lease=gen_random_uuid(),lease_until=clock_timestamp()-interval '1 second'
            WHERE id=@job
            """))
        {
            abandon.Parameters.AddWithValue("job", job);
            await abandon.ExecuteNonQueryAsync();
        }
        await handler.HandleAsync(new(job), default);
        await handler.HandleAsync(new(job), default);
        var complete = await jobs.JobAsync(job, driver, default);
        Assert.Equal("Completed", complete.State);
        Assert.Equal(2, complete.Processed);
        var (page, total) = await jobs.PageAsync(job, driver, null, 10, default);
        Assert.Equal(2, page.Count);
        Assert.Equal(2, total);
        var next = await jobs.PageAsync(job, driver, page[0].Id, 1, default);
        Assert.Equal(page[1].Id, next.Items.Single().Id);
        Assert.Equal(total, next.TotalCount);

        var fixedTrip = ports.Trip;
        ports.Trip = fixedTrip with { FlexibleFinish = new(fixedTrip.CurrentRoute.Stops[^1].Stop.Visit.Place, 50) };
        var limitedMap = new SearchTests.Map();
        var limitedSearch = new InsertionSearch(limitedMap, new ExtremePointsStrategy(), new LoadPlanVerifier(),
            new SearchTests.Hash(), TimeProvider.System, new(FinalVariants: 1));
        var limitedHandler = new ComputeHandler(db, index, access, ports, limitedSearch, new(1, 1));
        var flexibleJob = await jobs.CommandAsync(driver, ports.Trip.Id, "start", Guid.NewGuid().ToString(), "", _ => null, default);
        await limitedHandler.HandleAsync(new(flexibleJob.Id), default);
        var firstPass = await jobs.JobAsync(flexibleJob.Id, driver, default);
        Assert.Equal(("Partial", "CandidateBudget", 1), (firstPass.State, firstPass.Reason, firstPass.Processed));
        await Continue(firstPass);
        await limitedHandler.HandleAsync(new(flexibleJob.Id), default);
        var lastPass = await jobs.JobAsync(flexibleJob.Id, driver, default);
        Assert.Equal(("Partial", "VariantBudget", 2), (lastPass.State, lastPass.Reason, lastPass.Processed));
        Assert.Equal(2, (await jobs.PageAsync(flexibleJob.Id, driver, null, 10, default)).TotalCount);
        Assert.Equal(2, limitedMap.Routes);
        Assert.Equal(ErrorCodes.StateConflict, (await Assert.ThrowsAsync<ContractFailure>(() => Continue(lastPass))).Code);
        ports.Trip = fixedTrip;
        // The ranked scan must cross a full batch even when Cargo rejects every entry in it.
        await using (var staleBatch = db.CreateCommand("""
            INSERT INTO matching.recommendations
                (id,job_id,cargo_id,cargo_version,valid_until,profit,extra_seconds,extra_meters,snapshot,summary)
            SELECT fake.id,job_id,fake.cargo_id,cargo_version,valid_until,999999999,extra_seconds,extra_meters,snapshot,
                   summary || jsonb_build_object('id',fake.id,'cargoId',fake.cargo_id)
            FROM matching.recommendations
            CROSS JOIN (SELECT gen_random_uuid() AS id, gen_random_uuid() AS cargo_id FROM generate_series(1,100)) fake
            WHERE matching.recommendations.id=@id
            """))
        {
            staleBatch.Parameters.AddWithValue("id", page[0].Id);
            await staleBatch.ExecuteNonQueryAsync();
        }
        var afterStaleBatch = await jobs.PageAsync(job, driver, null, 1, default);
        Assert.Equal(page.Select(item => item.Id), afterStaleBatch.Items.Select(item => item.Id));
        Assert.Equal(total, afterStaleBatch.TotalCount);
        Assert.NotNull(await jobs.GetAsync(page[0].Id, driver, default));
        Assert.Null(await jobs.GetAsync(page[0].Id, Guid.NewGuid(), default));
        int callsBeforeReading = map.Routes;
        await CheckHttpAsync(db, ports, map, jobs, driver, job, page[0].Id);
        Assert.Equal(callsBeforeReading, map.Routes);
        Assert.NotNull(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
        var originalCargo = ports.Cargos[page[0].CargoId];
        ports.Cargos[originalCargo.Id] = originalCargo with { Version = originalCargo.Version + 1 };
        Assert.Null(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
        var revised = await jobs.PageAsync(job, driver, page[0].Id, 1, default);
        Assert.Equal(page[1].Id, revised.Items.Single().Id);
        Assert.Equal(1, revised.TotalCount);
        ports.Cargos[originalCargo.Id] = originalCargo with { State = CargoState.Cancelled };
        Assert.Null(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
        ports.Cargos[originalCargo.Id] = originalCargo with { ExpiresAt = DateTimeOffset.UnixEpoch };
        Assert.Null(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
        ports.Cargos[originalCargo.Id] = originalCargo;
        ports.Vehicle = ports.Vehicle with { Version = ports.Vehicle.Version + 1 };
        Assert.Null(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
        ports.Vehicle = SearchTests.Vehicle;
        ports.ActorEnabled = false;
        Assert.Equal(ErrorCodes.Forbidden, (await Assert.ThrowsAsync<ContractFailure>(
            () => jobs.GetCurrentAsync(job, page[0].Id, driver, default))).Code);
        ports.ActorEnabled = true;
        await using (var expiry = db.CreateCommand(
            "UPDATE matching.recommendations SET valid_until=@until WHERE id=@id"))
        {
            expiry.Parameters.AddWithValue("id", page[0].Id);
            var until = expiry.Parameters.AddWithValue("until", DateTimeOffset.UnixEpoch);
            await expiry.ExecuteNonQueryAsync();
            Assert.Null(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
            Assert.Equal(1, (await jobs.PageAsync(job, driver, null, 10, default)).TotalCount);
            Assert.NotNull(await jobs.GetAsync(page[0].Id, driver, default));
            until.Value = page[0].ValidUntil;
            await expiry.ExecuteNonQueryAsync();
        }
        await SetLegacyRadiusAsync(25_001);
        Assert.Equal(0, (await jobs.PageAsync(job, driver, null, 10, default)).TotalCount);
        Assert.Null(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
        Assert.Equal(ErrorCodes.StaleVersion, (await Assert.ThrowsAsync<ContractFailure>(
            () => jobs.GetAsync(page[0].Id, driver, default))).Code);
        await SetLegacyRadiusAsync(25_000);

        var plannedTrip = ports.Trip;
        var origin = new Point(55.000019, 37.000013);
        ports.Trip = plannedTrip with { State = TripState.Active, OriginForCalculation = origin, Version = plannedTrip.Version + 1 };
        commandKey = Guid.NewGuid().ToString();
        var activeJob = await Start();
        await handler.HandleAsync(new(activeJob.Id), default);
        var activeItem = Assert.Single((await jobs.PageAsync(activeJob.Id, driver, null, 10, default)).Items);
        var active = await jobs.GetCurrentAsync(activeJob.Id, activeItem.Id, driver, default);
        Assert.True(active.HasValue);
        var activeRoutes = Assert.IsType<ActiveRouteComparison>(active.Value.ActiveRoutes);
        Assert.Equal(origin, activeRoutes.Baseline[0][0]);
        Assert.Equal(origin, activeRoutes.Proposal[0][0]);
        Assert.Equal(origin, activeRoutes.Stops[0]);
        Assert.NotEqual(origin, active.Value.Snapshot.ProposedRoute.Route.Lines[0][0]);
        await using (var stripComparison = db.CreateCommand(
            "UPDATE matching.recommendations SET snapshot=snapshot - 'activeRoutes' WHERE id=@id"))
        {
            stripComparison.Parameters.AddWithValue("id", activeItem.Id);
            await stripComparison.ExecuteNonQueryAsync();
        }
        var historical = await jobs.GetCurrentAsync(activeJob.Id, activeItem.Id, driver, default);
        Assert.True(historical.HasValue);
        Assert.Null(historical.Value.ActiveRoutes);
        Assert.Equal(active.Value.Snapshot.PlanHash, (await jobs.GetAsync(activeItem.Id, driver, default))!.PlanHash);
        ports.Trip = plannedTrip;

        commandKey = Guid.NewGuid().ToString();
        var cancelled = await Start();
        map.Block();
        var interrupted = handler.HandleAsync(new(cancelled.Id), default);
        await map.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await jobs.CommandAsync(driver, cancelled.Id, "cancel", Guid.NewGuid().ToString(), "", _ => null, default);
        await interrupted.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(map.TokenCancelled);
        Assert.Equal("Cancelled", (await jobs.JobAsync(cancelled.Id, driver, default)).State);
        Assert.Empty((await jobs.PageAsync(cancelled.Id, driver, null, 10, default)).Items);

        commandKey = Guid.NewGuid().ToString();
        var limited = await Start();
        map.Block();
        var timedHandler = new ComputeHandler(db, index, access, ports, search, new(1, 1, 1));
        await timedHandler.HandleAsync(new(limited.Id), default);
        var timed = await jobs.JobAsync(limited.Id, driver, default);
        Assert.Equal("Deadline", timed.Reason);
        Assert.Equal(0, timed.Processed);

        map.Resume();
        commandKey = Guid.NewGuid().ToString();
        var retry = await Start();
        map.Unavailable = true;
        await handler.HandleAsync(new(retry.Id),default);
        var outage = await jobs.JobAsync(retry.Id,driver,default);
        Assert.Equal(("Partial",ErrorCodes.ProviderUnavailable,0),(outage.State,outage.Reason,outage.Processed));
        map.Unavailable = false;
        await Continue(outage);
        await handler.HandleAsync(new(retry.Id),default);
        Assert.Single((await jobs.PageAsync(retry.Id, driver, null, 10, default)).Items);

        var measure = new ComputeHandler(db, index, access, ports, search, new());
        double[] durations = new double[30];
        for (int i = -3; i < durations.Length; i++)
        {
            commandKey = Guid.NewGuid().ToString();
            var start = Stopwatch.GetTimestamp();
            var benchmark = await Start();
            await measure.HandleAsync(new(benchmark.Id), default);
            if (i >= 0) durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var state = await jobs.JobAsync(benchmark.Id, driver, default);
            Assert.Equal("Completed", state.State);
            Assert.Equal(2, state.Processed);
        }
        Array.Sort(durations);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"postgres jobs=30 warmup=3 candidates=2 p50={durations[14]:F3}ms p95={durations[28]:F3}ms p99={durations[29]:F3}ms"));

        commandKey = Guid.NewGuid().ToString();
        var racing = await Start();
        map.Block();
        var oldPass = handler.HandleAsync(new(racing.Id), default);
        await map.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var previousTrip = ports.Trip;
        var revisedTrip = previousTrip with { Version = previousTrip.Version + 1, SearchRadiusMeters = 100_000 };
        ports.Trip = revisedTrip;
        Assert.Equal(ErrorCodes.StaleVersion, (await jobs.JobAsync(job, driver, default)).Reason);
        Assert.Empty((await jobs.PageAsync(job, driver, null, 10, default)).Items);
        Assert.Null(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
        var oldPartial = await jobs.JobAsync(retry.Id, driver, default);
        Assert.Equal(ErrorCodes.StaleVersion, (await Assert.ThrowsAsync<ContractFailure>(() => Continue(oldPartial))).Code);
        map.Resume();
        await oldPass;
        Assert.Equal(0, (await jobs.JobAsync(racing.Id, driver, default)).Processed);
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await new RecommendationInvalidation().InvalidateTripAsync(revisedTrip.Id, driver, revisedTrip.Version,
                transaction, default);
            await transaction.CommitAsync();
        }
        Assert.Null(await jobs.GetCurrentAsync(job, page[0].Id, driver, default));
        Assert.Equal(ErrorCodes.StaleVersion, (await Assert.ThrowsAsync<ContractFailure>(
            () => jobs.GetAsync(page[0].Id, driver, default))).Code);
        Assert.Equal(ErrorCodes.PreconditionFailed,
            (await Assert.ThrowsAsync<ContractFailure>(() => Continue(oldPartial))).Code);

        Task<JobView> Continue(JobView view) => jobs.CommandAsync(driver, view.Id, "continue", Guid.NewGuid().ToString(),
            view.Version.ToString(), v => v == view.Version ? null : new(ErrorCodes.PreconditionFailed), default);
        async Task SetLegacyRadiusAsync(int meters)
        {
            await using var legacy = db.CreateCommand("""
                UPDATE matching.jobs SET settings=jsonb_set(settings,'{budget,radiusMeters}',to_jsonb($2::int))
                WHERE id=$1
                """);
            legacy.Parameters.Add(new NpgsqlParameter { Value = job });
            legacy.Parameters.Add(new NpgsqlParameter { Value = meters });
            await legacy.ExecuteNonQueryAsync();
        }
        async Task CheckRadiusAsync()
        {
            (int Pickup, int Dropoff)[] distances = [(25000, 25000), (25000, 25001), (25000, 450000), (500001, 25000)];
            foreach (var (distance, indexOfDistance) in distances.Select((distance, i) => (distance, i)))
            {
                var cargo = SearchTests.Cargo(40 + indexOfDistance);
                ports.Cargos.Add(cargo.Id, cargo);
                await Project(cargo, 1, CargoState.Published);
                await using var shift = db.CreateCommand("""
                    UPDATE matching.cargo_candidates SET
                      pickup=ST_Project('SRID=4326;POINT(37 55)'::geography,$2,-pi()/2),
                      dropoff=ST_Project('SRID=4326;POINT(37 55)'::geography,$3,-pi()/2)
                    WHERE cargo_id=$1
                    """);
                shift.Parameters.Add(new NpgsqlParameter { Value = cargo.Id });
                shift.Parameters.Add(new NpgsqlParameter { Value = (double)distance.Pickup });
                shift.Parameters.Add(new NpgsqlParameter { Value = (double)distance.Dropoff });
                await shift.ExecuteNonQueryAsync();
            }
            await AssertIds(25_000, 10, 11, 40);
            await AssertIds(100_000, 10, 11, 40, 41);
            await AssertIds(500_000, 10, 11, 40, 41, 42);
            foreach (int n in new[] { 40, 41, 42, 43 })
                await Project(ports.Cargos[SearchTests.Id(n)], 2, CargoState.Cancelled);

            async Task AssertIds(int meters, params int[] expected)
            {
                var trip = ports.Trip with { SearchRadiusMeters = meters };
                List<Guid> ids = [];
                CandidateKey? cursor = null;
                while (true)
                {
                    var batch = await index.PageAsync(trip, SearchTests.Vehicle, cursor, 2, default);
                    if (batch.Count == 0) break;
                    ids.AddRange(batch.Select(key => key.Id));
                    cursor = batch[^1];
                }
                Assert.Equal(expected.Select(SearchTests.Id), ids);
            }
        }
        async Task Project(CargoSnapshot c, long version, CargoState state)
        {
            await using var connection = await db.OpenConnectionAsync();
            await using var inbox = await connection.BeginTransactionAsync();
            await index.ApplyAsync(new(Guid.NewGuid(),
                state == CargoState.Published ? CargoEventTypes.Published : CargoEventTypes.Cancelled, 1, c.Id, version,
                SearchTests.Start, Guid.NewGuid(), Guid.NewGuid(), new(c.Id, c.ShipperId, state)), inbox, default);
            await inbox.CommitAsync();
        }
    }

    [MatchingPostgresFact]
    public async Task ManualPairUsesAuthoritativeInputsOutsideCorridorAndHonorsBudgets()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("WAYCARGO_MATCHING_TEST_POSTGRES")!);
        await using var context = new MatchingDbContext(new DbContextOptionsBuilder<MatchingDbContext>().UseNpgsql(db,
            o => o.MigrationsHistoryTable("__ef_migrations", "matching")).Options);
        await context.Database.MigrateAsync();
        var ports = new Ports();
        var cargo = SearchTests.Cargo();
        cargo = cargo with { Id = Guid.NewGuid(), Pickup = Move(cargo.Delivery), Delivery = Move(cargo.Pickup) };
        ports.Cargos[cargo.Id] = cargo;
        var trip = ports.Trip = ports.Trip with { SearchRadiusMeters = 1000 };
        var map = new BlockingMap();
        var jobs = new MatchingJobs(db, new(ports, ports, ports, ports), ports, ports);
        var projection = new CandidateProjection(db, ports, map);
        var published = new IntegrationEvent<CargoChanged>(Guid.NewGuid(), CargoEventTypes.Published,
            1, cargo.Id, cargo.Version, DateTimeOffset.UtcNow, Guid.NewGuid(), Guid.NewGuid(),
            new(cargo.Id, cargo.ShipperId, CargoState.Published));
        await using (var connection = await db.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await projection.ApplyAsync(published, tx, default);
            await tx.CommitAsync();
        }
        Assert.DoesNotContain(await projection.PageAsync(trip, ports.Vehicle, null, 100, default), item => item.Id == cargo.Id);

        await using var app = await StartMatchingHttpAsync(db, ports, map, jobs, new(DeadlineSeconds: 2));
        using var owner = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        owner.DefaultRequestHeaders.Add("X-Actor", trip.DriverId.ToString());
        using var outsider = new HttpClient { BaseAddress = owner.BaseAddress };
        outsider.DefaultRequestHeaders.Add("X-Actor", Guid.NewGuid().ToString());
        var key = Guid.NewGuid().ToString();
        var path = $"/api/v1/trips/{trip.Id}/manual-recommendations/{cargo.Id}";

        await FailureAsync(CalculateAsync(outsider, path, key), HttpStatusCode.NotFound, ErrorCodes.NotFound);
        ports.Eligible = false;
        await RejectAsync(ErrorCodes.Forbidden, HttpStatusCode.Forbidden);
        ports.Eligible = true;
        ports.Cargos[cargo.Id] = cargo with { State = CargoState.Assigned };
        await RejectAsync(ErrorCodes.NotFound, HttpStatusCode.NotFound);
        ports.Cargos[cargo.Id] = cargo with { State = CargoState.Draft };
        await RejectAsync(ErrorCodes.NotFound, HttpStatusCode.NotFound);
        ports.Cargos[cargo.Id] = cargo with { ExpiresAt = DateTimeOffset.UnixEpoch };
        await RejectAsync(ErrorCodes.Expired);
        ports.Cargos[cargo.Id] = cargo with { TotalMassKg = 200 };
        await RejectAsync(ErrorCodes.ProvenInfeasible);
        ports.Cargos[cargo.Id] = cargo with { Pieces = [cargo.Pieces[0] with { Size = new(4500, 1000, 1000) }] };
        await RejectAsync(ErrorCodes.ProvenInfeasible);
        ports.Cargos[cargo.Id] = cargo with { Pieces = [cargo.Pieces[0] with { ConstraintsKnown = false }] };
        await RejectAsync(ErrorCodes.NeedsManualReview);
        ports.Cargos[cargo.Id] = cargo with { Pieces = [cargo.Pieces[0] with { IncompatibleTags = ["test"] }] };
        ports.Vehicle = ports.Vehicle with { Tags = ["test"] };
        await RejectAsync(ErrorCodes.ProvenInfeasible);
        ports.Vehicle = SearchTests.Vehicle;
        ports.Cargos[cargo.Id] = cargo with { Pickup = cargo.Pickup with { Window = new(SearchTests.Start.AddHours(-2), SearchTests.Start.AddHours(-1)) } };
        await RejectAsync(ErrorCodes.NoRoute, HttpStatusCode.UnprocessableEntity);
        ports.Cargos[cargo.Id] = cargo;

        map.Resume();
        ports.Trip = trip with { MaxExtraMeters = 0 };
        await RejectAsync(ErrorCodes.NoRoute, HttpStatusCode.UnprocessableEntity);
        ports.Trip = trip with { MaxExtraSeconds = 0 };
        await RejectAsync(ErrorCodes.NoRoute, HttpStatusCode.UnprocessableEntity);
        ports.Trip = trip;
        map.Unavailable = true;
        await RejectAsync(ErrorCodes.ProviderUnavailable, HttpStatusCode.ServiceUnavailable);
        map.Unavailable = false;
        map.Block();
        await RejectAsync(ErrorCodes.NotFoundWithinBudget);
        Assert.True(map.TokenCancelled);

        map.Block();
        var calculating = CalculateAsync(owner, path, key);
        await map.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await FailureAsync(CalculateAsync(owner, path, key), HttpStatusCode.TooManyRequests, ErrorCodes.QuotaExceeded);
        ports.Cargos[cargo.Id] = cargo with { Version = cargo.Version + 1 };
        map.Resume();
        await FailureAsync(calculating, HttpStatusCode.Conflict, ErrorCodes.StaleVersion);
        cargo = ports.Cargos[cargo.Id];

        using var success = await CalculateAsync(owner, path, key);
        var recommendation = await ReadIdAsync(success);
        var detailPath = $"/api/v1/manual-recommendations/{recommendation}";
        int calls = map.Routes;
        using var replay = await CalculateAsync(owner, path, key);
        Assert.Equal(recommendation, await ReadIdAsync(replay));
        await FailureAsync(CalculateAsync(owner, path.Replace(cargo.Id.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal), key),
            HttpStatusCode.Conflict, ErrorCodes.StateConflict);
        await FailureAsync(outsider.GetAsync(detailPath), HttpStatusCode.NotFound, ErrorCodes.NotFound);
        using var detail = await owner.GetAsync(detailPath);
        Assert.True(detail.Headers.CacheControl is { Private: true, NoStore: true });
        using var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal("Manual", json.RootElement.GetProperty("source").GetString());
        Assert.Equal("MultiLineString", json.RootElement.GetProperty("baselineRoute").GetProperty("type").GetString());
        Assert.Equal("MultiLineString", json.RootElement.GetProperty("route").GetProperty("type").GetString());
        Assert.Equal(calls, map.Routes);
        var stored = Assert.IsType<RecommendationSnapshot>(await jobs.GetAsync(recommendation, trip.DriverId, default));
        Assert.Null(stored.JobId);
        Assert.Equal(RecommendationSource.Manual, stored.Source);
        Assert.NotEmpty(stored.PlanHash);
        Assert.NotEmpty(stored.Terms.TermsHash);

        ports.Vehicle = ports.Vehicle with { Version = 2 };
        await FailureAsync(owner.GetAsync(detailPath), HttpStatusCode.Conflict, ErrorCodes.StaleVersion);
        ports.Vehicle = SearchTests.Vehicle;
        ports.Cargos[cargo.Id] = cargo with { Version = cargo.Version + 1 };
        await FailureAsync(owner.GetAsync(detailPath), HttpStatusCode.Conflict, ErrorCodes.StaleVersion);
        ports.Cargos[cargo.Id] = cargo;
        ports.Trip = trip with { State = TripState.Active, Version = 2, OriginForCalculation = new(55.000019, 37.000013) };
        await FailureAsync(owner.GetAsync(detailPath), HttpStatusCode.Conflict, ErrorCodes.StaleVersion);
        using var active = await CalculateAsync(owner, path, Guid.NewGuid().ToString());
        Guid activeId = await ReadIdAsync(active);
        calls = map.Routes;
        using var activeJson = JsonDocument.Parse(await owner.GetStringAsync($"/api/v1/manual-recommendations/{activeId}"));
        var firstPoint = activeJson.RootElement.GetProperty("baselineRoute").GetProperty("coordinates")[0][0];
        Assert.Equal(ports.Trip.OriginForCalculation.Longitude, firstPoint[0].GetDouble());
        Assert.Equal(ports.Trip.OriginForCalculation.Latitude, firstPoint[1].GetDouble());
        Assert.Equal(calls, map.Routes);

        await using (var expire = db.CreateCommand("""
            UPDATE matching.recommendations SET valid_until='2000-01-01T00:00:00Z',
                snapshot=jsonb_set(snapshot,'{validUntil}','"2000-01-01T00:00:00.0000000Z"')
            WHERE id=@id
            """))
        {
            expire.Parameters.AddWithValue("id", activeId);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        }
        await FailureAsync(owner.GetAsync($"/api/v1/manual-recommendations/{activeId}"),
            HttpStatusCode.Conflict, ErrorCodes.Expired);

        map.Block();
        using var cancel = new CancellationTokenSource();
        var cancelled = CalculateAsync(owner, path, Guid.NewGuid().ToString(), cancel.Token);
        await map.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await map.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Task RejectAsync(string code, HttpStatusCode status = HttpStatusCode.Conflict) =>
            FailureAsync(CalculateAsync(owner, path, key), status, code);

        static Visit Move(Visit visit) => visit with
        {
            Place = visit.Place with { Location = new(55.02, visit.Place.Location.Longitude) }
        };
    }

    private static async Task<HttpResponseMessage> CalculateAsync(HttpClient client, string path, string key, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request, ct);
    }

    private static async Task FailureAsync(Task<HttpResponseMessage> operation, HttpStatusCode status, string code)
    {
        using var response = await operation;
        Assert.Equal(status, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
    }

    private static async Task<Guid> ReadIdAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<WebApplication> StartMatchingHttpAsync(NpgsqlDataSource db, Ports ports,
        IRoutingProvider map, MatchingJobs jobs, PassBudget? budget = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(db).AddSingleton<ICargoReadService>(ports)
            .AddSingleton<IVehicleReadService>(ports).AddSingleton<ITripSnapshotReader>(ports)
            .AddSingleton<ITripAvailabilityReader>(ports).AddSingleton<IInitialTripPlanner>(ports)
            .AddSingleton<IDocumentReader>(ports).AddSingleton<IActorReader>(ports)
            .AddSingleton<IMatchingOutbox>(ports)
            .AddSingleton(map).AddSingleton<ILoadFeasibilityStrategy, ExtremePointsStrategy>()
            .AddSingleton<ILoadPlanVerifier, LoadPlanVerifier>().AddMatching(budget).AddSingleton(jobs);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentActor, HttpActor>();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(o => WireJson.Configure(o.SerializerOptions));
        builder.Services.AddOpenApi(o => o.DescribeMatching("test"));
        var app = builder.Build();
        app.MapOpenApi();
        app.MapMatching();
        await app.StartAsync();
        return app;
    }

    private static async Task CheckHttpAsync(NpgsqlDataSource db, Ports ports, IRoutingProvider map,
        MatchingJobs jobs, Guid driver, Guid job, Guid recommendation)
    {
        await using var app = await StartMatchingHttpAsync(db, ports, map, jobs);
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        using var spec = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = spec.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/v1/trips/{id}/matching-jobs", out _));
        var url = $"/api/v1/matching-jobs/{job}/recommendations/{recommendation}";
        using var anonymous = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Add("X-Actor", Guid.NewGuid().ToString());
        using var foreign = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        client.DefaultRequestHeaders.Remove("X-Actor");
        client.DefaultRequestHeaders.Add("X-Actor", driver.ToString());
        using var wrongJob = await client.GetAsync($"/api/v1/matching-jobs/{Guid.NewGuid()}/recommendations/{recommendation}");
        Assert.Equal(HttpStatusCode.NotFound, wrongJob.StatusCode);
        using var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
        var json = await response.Content.ReadAsStringAsync();
        Assert.Equal(json, await client.GetStringAsync(url));
        Assert.DoesNotContain("private", json, StringComparison.OrdinalIgnoreCase);
        using var detail = JsonDocument.Parse(json);
        var saved = Assert.IsType<RecommendationSnapshot>(await jobs.GetAsync(recommendation, driver, default));
        AssertLines(SearchTests.Trip().CurrentRoute.Route.Lines, detail.RootElement.GetProperty("baselineRoute"));
        AssertLines(saved.ProposedRoute.Route.Lines, detail.RootElement.GetProperty("route"));
        Assert.Equal(["Pickup", "Delivery"], detail.RootElement.GetProperty("cargoStops").EnumerateArray()
            .Select(stop => stop.GetProperty("kind").GetString()));
        Assert.Equal(2, detail.RootElement.GetProperty("baselineStops").GetArrayLength());
        Assert.Equal(JsonValueKind.String, detail.RootElement.GetProperty("additionalMeters").ValueKind);
        using var list = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/matching-jobs/{job}/recommendations?limit=1"));
        Assert.NotNull(list.RootElement.GetProperty("nextCursor").GetString());

        static void AssertLines(ImmutableArray<ImmutableArray<Point>> lines, JsonElement geometry)
        {
            Assert.Equal("MultiLineString", geometry.GetProperty("type").GetString());
            Assert.Equal(lines.Length, geometry.GetProperty("coordinates").GetArrayLength());
            foreach (var (line, segment) in lines.Zip(geometry.GetProperty("coordinates").EnumerateArray()))
                Assert.Equal(line.SelectMany(p => new[] { p.Longitude, p.Latitude }),
                    segment.EnumerateArray().SelectMany(point => point.EnumerateArray().Select(axis => axis.GetDouble())));
        }
    }

    private sealed class HttpActor(IHttpContextAccessor http) : ICurrentActor
    {
        public Guid? UserId => Guid.TryParse(http.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers["X-Actor"], out var id)) return Task.FromResult(AuthenticateResult.NoResult());
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
        }
    }

    private sealed class BlockingMap : IRoutingProvider
    {
        private readonly SearchTests.Map inner = new();
        internal bool Unavailable { set => inner.Unavailable = value; }
        private TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool TokenCancelled => Cancelled.Task.IsCompletedSuccessfully;
        internal void Block()
        {
            Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        internal void Resume() => release.TrySetResult();
        public int Routes => inner.Routes;
        public Task<RouteResult> RouteAsync(RouteRequest r, CancellationToken ct) => inner.RouteAsync(r, ct);
        public async Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest r, CancellationToken ct)
        {
            Started.TrySetResult();
            try { await release.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return await inner.MatrixAsync(r, ct);
        }
    }

    private sealed class Ports : ICargoReadService, IVehicleReadService, ITripSnapshotReader, IDocumentReader,
        IActorReader, IMatchingOutbox, ITripAvailabilityReader, IInitialTripPlanner
    {
        internal TripSnapshot Trip = SearchTests.Trip();
        internal VehicleSpecSnapshot Vehicle = SearchTests.Vehicle;
        internal bool ActorEnabled = true;
        internal bool Eligible = true;
        internal bool FailOutbox;
        internal Guid LastPublishedJob;
        internal Dictionary<Guid, CargoSnapshot> Cargos = Enumerable.Range(10, 5).Select(i =>
        {
            var c = SearchTests.Cargo(i);
            return i switch
            {
                12 => c with { Delivery = c.Delivery with { Place = c.Delivery.Place with { Location = new(40, 40) } } },
                13 => c with { TotalMassKg = 200 },
                _ => c
            };
        }).ToDictionary(c => c.Id);
        public Task<ImmutableArray<CargoSnapshot>> GetPublishedAsync(ImmutableArray<Guid> ids, CancellationToken ct) =>
            Task.FromResult(ids.Where(Cargos.ContainsKey).Select(id => Cargos[id]).Where(c => c.State == CargoState.Published &&
                c.ExpiresAt > DateTimeOffset.UtcNow).ToImmutableArray());
        public Task<CargoSnapshot?> GetAsync(Guid id, ReadMode mode, CancellationToken ct) => Task.FromResult(Cargos.GetValueOrDefault(id));
        Task<VehicleSpecSnapshot?> IVehicleReadService.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
            Task.FromResult<VehicleSpecSnapshot?>(Vehicle);
        Task<TripSnapshot?> ITripSnapshotReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) => Task.FromResult<TripSnapshot?>(Trip);
        public Task<bool> HasCommitmentsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<TripAvailability> GetAsync(Guid driverId, Guid vehicleId, Window interval, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RoutePlanSnapshot> BuildAsync(VehicleSpecSnapshot vehicle, CargoSnapshot cargo, ImmutableArray<Stop> stops,
            Window interval, ImmutableArray<Window> unavailable, CancellationToken ct) => throw new NotSupportedException();
        Task<ActorSnapshot?> IActorReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
            Task.FromResult<ActorSnapshot?>(new(id, 1, ActorEnabled, true, [BusinessRole.Driver]));
        Task<DocumentSnapshot?> IDocumentReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) => throw new NotSupportedException();
        public Task<DocumentEligibility?> GetEligibilityAsync(Guid driver, Guid vehicle, ReadMode mode, CancellationToken ct) =>
            Task.FromResult<DocumentEligibility?>(Eligible ? new(SearchTests.Id(55), 1, SearchTests.Id(56), 1) : null);
        public async Task AppendAsync(ComputeMatching command, NpgsqlTransaction tx, CancellationToken ct)
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO public.test_outbox VALUES (@id)", tx.Connection, tx);
            cmd.Parameters.AddWithValue("id", command.JobId);
            await cmd.ExecuteNonQueryAsync(ct);
            LastPublishedJob = command.JobId;
            if (FailOutbox) throw new InvalidOperationException("Synthetic failure after Outbox append.");
        }
    }
}
