using System.Net;
using System.Net.Http.Json;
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
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;
using WayCargo.Trips.Infrastructure;
using WayCargo.Trips.Presentation;

namespace WayCargo.Trips.Tests;

public sealed class TripsPostgresFactAttribute : FactAttribute
{
    public TripsPostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYCARGO_TRIPS_TEST_POSTGRES")))
        {
            Skip = "Set WAYCARGO_TRIPS_TEST_POSTGRES to a dedicated PostGIS database.";
        }
    }
}

public sealed class TripsPostgresTheoryAttribute : TheoryAttribute
{
    public TripsPostgresTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYCARGO_TRIPS_TEST_POSTGRES")))
            Skip = "Set WAYCARGO_TRIPS_TEST_POSTGRES to a dedicated PostGIS database.";
    }
}

public sealed partial class PostgresTripsTests
{
    private const string Trips = "/api/v1/trips";

    [TripsPostgresFact]
    public async Task ReplanRestoresTheOriginalFinishOfAnActiveHistoricalTripAndKeepsItsArchive()
    {
        await using var app = await StartAsync();
        await using var requestScope = app.Services.CreateAsyncScope();
        var services = requestScope.ServiceProvider;
        var ports = services.GetRequiredService<TestPorts>();
        var store = services.GetRequiredService<ITripStore>();
        var transaction = services.GetRequiredService<ITripsCommandScope>();
        var input = TripTests.Spec(ports.Vehicle) with { FinishMode = TripFinishMode.Flexible, FrozenHorizonSeconds = 0 };
        ports.Now = input.Departure.AddMinutes(5);
        var draft = Trip.Create(ports.Driver, input);
        var original = draft.Input.Stops[^1].Visit;
        var current = TripTests.VisitAt(56.1, 38.1, input.Departure, input.LatestEnd, 0);
        var originalStops = TripTests.Stops(draft);
        var legacyStops = originalStops.SetItem(1, originalStops[1] with { Visit = current });
        var plan = await services.GetRequiredService<TripPlanner>().BuildAsync(draft, ports.Spec, legacyStops, default);
        var historical = draft.WithPlan(plan with { Capacity = TripPlanner.Capacity(plan, ports.Spec, []) }, 1)
            .Activate(ports.Now, 1).Complete(legacyStops[0].Id, null, null, ports.Now);
        await transaction.ExecuteAsync(async ct => { await store.SaveAsync(historical, null, ct); return historical; }, default);
        var path = $"{Trips}/{draft.Id}";
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        using var read = await SendAsync(client, HttpMethod.Get, path, ports.Driver);
        var loaded = await ReadAsync(read, HttpStatusCode.OK);
        Assert.Equal(2, loaded.Plan!.Stops.Length);
        Assert.Equal(current, loaded.Plan.Stops[^1].Stop.Visit);

        using var replan = await SendAsync(client, HttpMethod.Post, path + "/replan", ports.Driver,
            key: "historical-replan", version: loaded.Version);
        var replanned = await ReadAsync(replan, HttpStatusCode.OK);
        Assert.Equal(loaded.Plan.Stops[0], replanned.Plan!.Stops[0]);
        var waypoint = replanned.Plan.Stops[1].Stop;
        Assert.Equal((draft.Id, StopKind.Waypoint, original), (waypoint.Id, waypoint.Kind, waypoint.Visit));
        Assert.Equal(current, replanned.Plan.Stops[^1].Stop.Visit);
        await using var archive = services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            SELECT snapshot::text FROM trips.route_plans WHERE trip_id=$1 AND version=$2
            """);
        archive.Parameters.AddWithValue(draft.Id);
        archive.Parameters.AddWithValue(loaded.Plan.Version);
        var previous = JsonSerializer.Deserialize<RoutePlanSnapshot>((string)(await archive.ExecuteScalarAsync())!, WireJson.Options)!;
        Assert.Equal(loaded.Plan.Stops.ToArray(), previous.Stops.ToArray());
    }

    [TripsPostgresFact]
    public async Task SearchRadiusSupportsLegacySnapshotsAndConditionalWrites()
    {
        await using var app = await StartAsync();
        var ports = app.Services.GetRequiredService<TestPorts>();
        var db = app.Services.GetRequiredService<NpgsqlDataSource>();
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        var oldInput = System.Text.Json.Nodes.JsonNode.Parse(
            JsonSerializer.Serialize(TripTests.Spec(ports.Vehicle), WireJson.Options))!.AsObject();
        oldInput.Remove("searchRadiusKm");
        using var created = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver, oldInput, "radius-create");
        var draft = await ReadAsync(created, HttpStatusCode.Created);
        Assert.Equal(25, draft.Input.SearchRadiusKm);
        string path = created.Headers.Location!.ToString();

        await using (var age = db.CreateCommand("""
            UPDATE trips.trips SET snapshot=snapshot #- '{input,searchRadiusKm}' WHERE id=$1
            """))
        {
            age.Parameters.Add(new NpgsqlParameter { Value = draft.Id });
            await age.ExecuteNonQueryAsync();
        }
        using var legacy = await SendAsync(client, HttpMethod.Get, path, ports.Driver);
        Assert.Equal(25, (await ReadAsync(legacy, HttpStatusCode.OK)).Input.SearchRadiusKm);
        await StatusAsync(client, HttpMethod.Patch, path + "/search-radius", ports.Driver, (HttpStatusCode)428);
        using var foreign = await Change(100, 1, ports.Other);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        foreach (var invalid in new object?[] { null, 1.5, 0, -1, 501, "100", true })
        {
            oldInput["searchRadiusKm"] = JsonSerializer.SerializeToNode(invalid);
            using var invalidCreate = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver, oldInput, "invalid");
            using var invalidEdit = await SendAsync(client, HttpMethod.Patch, path, ports.Driver, oldInput, version: 1);
            using var invalidChange = await Change(invalid, 1);
            var status = invalid is int ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.BadRequest;
            Assert.All(new[] { invalidCreate, invalidEdit, invalidChange }, reply => Assert.Equal(status, reply.StatusCode));
        }
        using var missing = await SendAsync(client, HttpMethod.Patch, path + "/search-radius", ports.Driver, new { }, version: 1);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var one = await Change(1, 1);
        Assert.Equal(1, (await ReadAsync(one, HttpStatusCode.OK)).Input.SearchRadiusKm);
        using var same = await Change(1, 2);
        Assert.Equal(one.Headers.ETag, same.Headers.ETag);

        var concurrent = await Task.WhenAll(Change(500, 2), Change(100, 2));
        using var winner = Assert.Single(concurrent, reply => reply.StatusCode == HttpStatusCode.OK);
        using var loser = Assert.Single(concurrent, reply => reply.StatusCode == HttpStatusCode.PreconditionFailed);
        var changed = await ReadAsync(winner, HttpStatusCode.OK);
        int saved = changed.Input.SearchRadiusKm;
        using var otherBoundary = await Change(saved == 500 ? 100 : 500, changed.Version);
        changed = await ReadAsync(otherBoundary, HttpStatusCode.OK);
        saved = changed.Input.SearchRadiusKm;
        var edit = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(changed.Input, WireJson.Options))!.AsObject();
        edit.Remove("searchRadiusKm");
        edit["maxExtraMeters"] = "50001";
        using var updated = await SendAsync(client, HttpMethod.Patch, path, ports.Driver, edit, version: changed.Version);
        var edited = await ReadAsync(updated, HttpStatusCode.OK);
        Assert.Equal(saved, edited.Input.SearchRadiusKm);

        using var plannedResponse = await SendAsync(client, HttpMethod.Post, path + "/plan", ports.Driver,
            key: "radius-plan", version: edited.Version);
        var planned = await ReadAsync(plannedResponse, HttpStatusCode.OK);
        using var plannedEdit = await SendAsync(client, HttpMethod.Patch, path, ports.Driver,
            planned.Input with { SearchRadiusKm = 25 }, version: planned.Version);
        var plannedChanged = await ReadAsync(plannedEdit, HttpStatusCode.OK);
        Assert.Equal(25, plannedChanged.Input.SearchRadiusKm);
        Assert.Equal(WireJson.Sha256(planned.Plan), WireJson.Sha256(plannedChanged.Plan));
        Assert.Equal(1, ports.RouteCalls);

        using var cancelled = await SendAsync(client, HttpMethod.Post, path + "/cancel", ports.Driver,
            key: "radius-cancel", version: plannedChanged.Version);
        var cancelledTrip = await ReadAsync(cancelled, HttpStatusCode.OK);
        using var afterCancel = await Change(100, cancelledTrip.Version);
        Assert.Equal(HttpStatusCode.Conflict, afterCancel.StatusCode);

        Task<HttpResponseMessage> Change(object? value, long version, Guid? actor = null) =>
            SendAsync(client, HttpMethod.Patch, path + "/search-radius", actor ?? ports.Driver,
                new { SearchRadiusKm = value }, version: version);
    }

    [TripsPostgresFact]
    public async Task HttpLifecycleChecksAccessReplaysPersistsPlanAndProtectsVehicle()
    {
        await using var app = await StartAsync();
        var ports = app.Services.GetRequiredService<TestPorts>();
        var id = ports.Driver;
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        using var api = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var createOperation = api.RootElement.GetProperty("paths").GetProperty(Trips).GetProperty("post");
        Assert.Contains(createOperation.GetProperty("parameters").EnumerateArray(),
            parameter => parameter.GetProperty("name").GetString() == "Idempotency-Key");
        Assert.Equal("string", api.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("Trip").GetProperty("properties").GetProperty("version").GetProperty("type").GetString());
        var spec = TripTests.Spec(ports.Vehicle);
        using var creation = await SendAsync(client, HttpMethod.Post, Trips, id, spec, "create");
        var first = await ReadAsync(creation, HttpStatusCode.Created);
        var path = creation.Headers.Location!.ToString();
        Assert.Equal("\"1\"", creation.Headers.ETag?.Tag);
        using var replay = await SendAsync(client, HttpMethod.Post, Trips, id, spec, "create");
        Assert.Equal(first.Id, (await ReadAsync(replay, HttpStatusCode.Created)).Id);
        using var mismatched = await SendAsync(client, HttpMethod.Post, Trips, id,
            spec with { LatestEnd = spec.LatestEnd.AddMinutes(1) }, "create");
        Assert.Equal(HttpStatusCode.Conflict, mismatched.StatusCode);
        await StatusAsync(client, HttpMethod.Get, path, null, HttpStatusCode.Unauthorized);
        await StatusAsync(client, HttpMethod.Get, path, ports.Shipper, HttpStatusCode.Forbidden);
        await StatusAsync(client, HttpMethod.Get, path, ports.Other, HttpStatusCode.NotFound);
        await StatusAsync(client, HttpMethod.Post, path + "/plan", id, (HttpStatusCode)428, "plan");
        await StatusAsync(client, HttpMethod.Post, path + "/plan", id, HttpStatusCode.PreconditionFailed, "plan", 2);

        ports.Eligible = false;
        await StatusAsync(client, HttpMethod.Post, path + "/plan", id, HttpStatusCode.Forbidden, "plan", 1);
        ports.Eligible = true;
        using var plannedResponse = await SendAsync(client, HttpMethod.Post, path + "/plan", id, key: "plan", version: 1);
        var planned = await ReadAsync(plannedResponse, HttpStatusCode.OK);
        Assert.Equal(TripState.Planned, planned.State);
        Assert.Equal(1, planned.Plan!.Version);
        Assert.Equal(16m, Assert.Single(planned.Plan.Capacity).RemainingM3);
        Assert.Equal(new TripTime(1200, 0, 0, 0), planned.Plan.Metrics!.Time);
        Assert.All(planned.Plan.Stops, stop => Assert.NotNull(stop.Timing));
        using var persistedResponse = await SendAsync(client, HttpMethod.Get, path, id);
        var persisted = await ReadAsync(persistedResponse, HttpStatusCode.OK);
        Assert.Equal(planned.Plan.Metrics, persisted.Plan!.Metrics);
        Assert.Equal(planned.Plan.Stops.Select(stop => stop.Timing), persisted.Plan.Stops.Select(stop => stop.Timing));

        await using var geometry = app.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            SELECT ST_SRID(geometry), ST_X(ST_StartPoint(ST_GeometryN(geometry,1))) FROM trips.route_plans
            WHERE trip_id=$1 AND version=1
            """);
        geometry.Parameters.Add(new NpgsqlParameter { Value = planned.Id });
        await using (var row = await geometry.ExecuteReaderAsync())
        {
            Assert.True(await row.ReadAsync());
            Assert.Equal(4326, row.GetInt32(0));
            Assert.Equal(37, row.GetDouble(1));
        }

        using var overlapCreation = await SendAsync(client, HttpMethod.Post, Trips, id, spec, "overlap");
        var overlapping = await ReadAsync(overlapCreation, HttpStatusCode.Created);
        await StatusAsync(client, HttpMethod.Post, $"{Trips}/{overlapping.Id}/plan", id, HttpStatusCode.Conflict, "overlap-plan", 1);
        using var adjacentCreation = await SendAsync(client, HttpMethod.Post, Trips, id,
            TripTests.Spec(ports.Vehicle, spec.LatestEnd), "adjacent");
        var adjacent = await ReadAsync(adjacentCreation, HttpStatusCode.Created);
        await StatusAsync(client, HttpMethod.Post, $"{Trips}/{adjacent.Id}/plan", id, HttpStatusCode.OK, "adjacent-plan", 1);
        await StatusAsync(client, HttpMethod.Post, path + "/activate", id, HttpStatusCode.OK, "activate", 2);
        ports.Now = adjacent.Input.Departure.AddMinutes(1);
        await StatusAsync(client, HttpMethod.Post, $"{Trips}/{adjacent.Id}/activate", id, HttpStatusCode.Conflict, "second-active", 2);
        await StatusAsync(client, HttpMethod.Post, path + "/finish", id, HttpStatusCode.Conflict, "finish", 3);
        foreach (var (stop, index) in planned.Plan.Stops.Select((stop, index) => (stop, index)))
        {
            await StatusAsync(client, HttpMethod.Post, $"{path}/stops/{stop.Stop.Id}/complete", id,
                HttpStatusCode.OK, $"stop-{index}", 3 + index);
        }
        await StatusAsync(client, HttpMethod.Post, path + "/finish", id, HttpStatusCode.OK, "finish", 5);
        using var finishedResponse = await SendAsync(client, HttpMethod.Get, path, id);
        var finished = await ReadAsync(finishedResponse, HttpStatusCode.OK);
        Assert.Equal(planned.Plan.Metrics, finished.Plan!.Metrics);
        Assert.All(finished.Plan.Stops, stop => Assert.NotNull(stop.Stop.ActualAt));
        using var afterFinish = await SendAsync(client, HttpMethod.Patch, path + "/search-radius", id,
            new { SearchRadiusKm = 100 }, version: 6);
        Assert.Equal(HttpStatusCode.Conflict, afterFinish.StatusCode);

        using var list = await SendAsync(client, HttpMethod.Get, Trips + "/mine?limit=1", id);
        var page = (await list.Content.ReadFromJsonAsync<TripPage>(WireJson.Options))!;
        Assert.Single(page.Items);
        Assert.NotNull(page.NextCursor);
        using var next = await SendAsync(client, HttpMethod.Get, $"{Trips}/mine?limit=1&cursor={page.NextCursor}", id);
        Assert.NotEqual(page.Items[0].Id, Assert.Single((await next.Content.ReadFromJsonAsync<TripPage>(WireJson.Options))!.Items).Id);
    }

    [TripsPostgresFact]
    public async Task EditAndReplanKeepStableStopsAndVersionedHistory()
    {
        await using var app = await StartAsync();
        var ports = app.Services.GetRequiredService<TestPorts>();
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        var spec = TripTests.Spec(ports.Vehicle);
        using var creation = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver, spec, "create");
        var draft = await ReadAsync(creation, HttpStatusCode.Created);
        var path = creation.Headers.Location!.ToString();
        using var planning = await SendAsync(client, HttpMethod.Post, path + "/plan", ports.Driver, key: "plan", version: 1);
        var planned = await ReadAsync(planning, HttpStatusCode.OK);
        var waypoint = new StopInput(null, StopKind.Waypoint,
            TripTests.VisitAt(55.5, 37.5, spec.Departure, spec.LatestEnd, 60));
        using var edit = await SendAsync(client, HttpMethod.Patch, path, ports.Driver,
            planned.Input with { Stops = planned.Input.Stops.Insert(1, waypoint) }, version: 2);
        var revised = await ReadAsync(edit, HttpStatusCode.OK);
        Assert.Equal(2, revised.Plan!.Version);
        Assert.Equal(planned.Input.Stops[0].Id, revised.Input.Stops[0].Id);
        Assert.Equal(planned.Input.Stops[^1].Id, revised.Input.Stops[^1].Id);
        var startId = revised.Plan.Stops[0].Stop.Id;
        await StatusAsync(client, HttpMethod.Post, path + "/activate", ports.Driver, HttpStatusCode.OK, "activate", 3);
        await StatusAsync(client, HttpMethod.Post, $"{path}/stops/{startId}/complete", ports.Driver,
            HttpStatusCode.OK, "start", 4);
        ports.Now = ports.Now.AddMinutes(2);
        var operationalBase = new OperationalBase(new(55.2, 37.2), ports.Now);
        using var replan = await SendAsync(client, HttpMethod.Post, path + "/replan", ports.Driver,
            new ReplanTrip(operationalBase), "replan", 5);
        var active = await ReadAsync(replan, HttpStatusCode.OK);
        Assert.Equal(4, active.Plan!.Version);
        Assert.Equal(operationalBase, active.Base);
        Assert.Equal(StopState.Completed, active.Plan.Stops[0].Stop.State);
        Assert.Equal(operationalBase.Location, active.Plan.Route.Lines[0][0]);
        Assert.Equal(operationalBase.At.AddMinutes(20), active.Plan.Stops[1].Arrival);
    }

    [TripsPostgresFact]
    public async Task ActiveEditPreservesHistoryAndRecalculatesOnlyTheUnprotectedSuffix()
    {
        await using var app = await StartAsync();
        var ports = app.Services.GetRequiredService<TestPorts>();
        ports.Now = TripTests.Start;
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        var spec = TripTests.Spec(ports.Vehicle) with { SearchRadiusKm = 200, MaxExtraMeters = 72_000 };
        var waypoint = new StopInput(null, StopKind.Waypoint,
            TripTests.VisitAt(55.5, 37.5, spec.Departure, spec.LatestEnd, 60));
        using var create = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver,
            spec with { Stops = spec.Stops.Insert(1, waypoint) }, "edit-active");
        var draft = await ReadAsync(create, HttpStatusCode.Created);
        Assert.Equal(spec.GetSearchSettings(), draft.Input.GetSearchSettings());
        var path = create.Headers.Location!.ToString();
        await StatusAsync(client, HttpMethod.Post, path + "/plan", ports.Driver, HttpStatusCode.OK, "plan", 1);
        await StatusAsync(client, HttpMethod.Post, path + "/activate", ports.Driver, HttpStatusCode.OK, "activate", 2);
        using var started = await SendAsync(client, HttpMethod.Post, path + $"/stops/{draft.Input.Stops[0].Id}/complete",
            ports.Driver, key: "start", version: 3);
        var active = await ReadAsync(started, HttpStatusCode.OK);
        var input = active.Input with { SearchRadiusKm = 300, MaxExtraSeconds = 600, Costs = new(0, null, 2, null, null) };
        using var edit = await SendAsync(client, HttpMethod.Patch, path, ports.Driver, input, version: 4);
        var edited = await ReadAsync(edit, HttpStatusCode.OK);
        Assert.Equal(WireJson.Sha256(active.Plan), WireJson.Sha256(edited.Plan));
        Assert.Equal(input.Costs, edited.Input.Costs);
        Assert.Equal(1, ports.RouteCalls);
        using var stale = await SendAsync(client, HttpMethod.Patch, path, ports.Driver, input, version: 4);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        using var blocked = await SendAsync(client, HttpMethod.Patch, path, ports.Driver,
            input with { Stops = input.Stops.RemoveAt(1), FrozenHorizonSeconds = 0 }, version: 5);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal(1, ports.RouteCalls);
        var rest = new WayCargo.BuildingBlocks.Domain.Window(ports.Now.AddMinutes(40), ports.Now.AddMinutes(55));
        using var suffix = await SendAsync(client, HttpMethod.Patch, path, ports.Driver,
            input with { Unavailable = [rest] }, version: 5);
        var rescheduled = await ReadAsync(suffix, HttpStatusCode.OK);
        Assert.Equal(2, ports.RouteCalls);
        Assert.Equal(edited.Plan!.Version + 1, rescheduled.Plan!.Version);
        Assert.Equal(edited.Plan.Stops.Take(2), rescheduled.Plan.Stops.Take(2));
        Assert.Equal(edited.Plan.Route.Lines[0].AsEnumerable(), rescheduled.Plan.Route.Lines[0].AsEnumerable());
        Assert.Equal(rest.End.AddMinutes(20), rescheduled.Plan.Stops[^1].Arrival);
    }

    [TripsPostgresFact]
    public async Task ReschedulingRejectsAnOverlapAndPreservesTheExistingReservation()
    {
        await using var app = await StartAsync();
        var ports = app.Services.GetRequiredService<TestPorts>();
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        var firstInput = TripTests.Spec(ports.Vehicle);
        var secondInput = firstInput with
        {
            Departure = firstInput.LatestEnd,
            LatestEnd = firstInput.LatestEnd.AddHours(3),
            Stops = [.. firstInput.Stops.Select(stop => stop with
            {
                Visit = stop.Visit with { Window = new(firstInput.LatestEnd, firstInput.LatestEnd.AddHours(3)) }
            })]
        };
        var first = await CreateAndPlanAsync(firstInput, "first");
        await CreateAndPlanAsync(secondInput, "second");
        string path = $"{Trips}/{first.Id}";
        using var overlap = await SendAsync(client, HttpMethod.Patch, path, ports.Driver,
            first.Input with { LatestEnd = first.Input.LatestEnd.AddMinutes(1) }, version: first.Version);
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
        using var loaded = await SendAsync(client, HttpMethod.Get, path, ports.Driver);
        Assert.Equal(WireJson.Sha256(first), WireJson.Sha256(await ReadAsync(loaded, HttpStatusCode.OK)));

        async Task<Trip> CreateAndPlanAsync(TripInput input, string key)
        {
            using var created = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver, input, key);
            var draft = await ReadAsync(created, HttpStatusCode.Created);
            using var planned = await SendAsync(client, HttpMethod.Post, $"{Trips}/{draft.Id}/plan",
                ports.Driver, key: key, version: draft.Version);
            return await ReadAsync(planned, HttpStatusCode.OK);
        }
    }

    [TripsPostgresFact]
    public async Task ParallelPlanWritesCannotReserveTheSameVehicle()
    {
        await using var app = await StartAsync();
        var ports = app.Services.GetRequiredService<TestPorts>();
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        var spec = TripTests.Spec(ports.Vehicle);
        using var a = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver, spec, "parallel-a");
        using var b = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver, spec, "parallel-b");
        var first = await ReadAsync(a, HttpStatusCode.Created);
        var second = await ReadAsync(b, HttpStatusCode.Created);
        var responses = await Task.WhenAll(
            SendAsync(client, HttpMethod.Post, $"{Trips}/{first.Id}/plan", ports.Driver, key: "first-plan", version: 1),
            SendAsync(client, HttpMethod.Post, $"{Trips}/{second.Id}/plan", ports.Driver, key: "second-plan", version: 1));
        using var firstResponse = responses[0];
        using var secondResponse = responses[1];
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, responses.Select(response => response.StatusCode).Order());
    }

    [TripsPostgresFact]
    public async Task OrderPortRequiresTransactionAndUpdatesActualPlacementsOnce()
    {
        await using var app = await StartAsync();
        var ports = app.Services.GetRequiredService<TestPorts>();
        await using var serviceScope = app.Services.CreateAsyncScope();
        var services = serviceScope.ServiceProvider;
        var store = services.GetRequiredService<ITripStore>();
        var reader = services.GetRequiredService<ITripSnapshotReader>();
        var assignment = services.GetRequiredService<ITripPlanPort>();
        var lifecycle = services.GetRequiredService<ITripOrderLifecyclePort>();
        var replanner = services.GetRequiredService<ITripReplanner>();
        var scope = services.GetRequiredService<ITripsCommandScope>();
        var planner = services.GetRequiredService<TripPlanner>();
        var now = TripTests.Start;
        var spec = TripTests.Spec(ports.Vehicle) with { FrozenHorizonSeconds = 0 };
        var draft = Trip.Create(ports.Driver, spec);
        var original = TripTests.Stops(draft);
        var route = await planner.BuildAsync(draft, ports.Spec, original, default);
        await scope.ExecuteAsync(async ct => { await store.SaveAsync(draft, null, ct); return draft; }, default);
        var started = draft.WithPlan(route with { Capacity = TripPlanner.Capacity(route, ports.Spec, []) }, 1)
            .Activate(now, 1).Complete(original[0].Id, null, null, now);
        await scope.ExecuteAsync(async ct => { await store.SaveAsync(started, 1, ct); return started; }, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.GetAsync(started.Id, ReadMode.ForUpdate, default));

        Guid cargoId = Guid.NewGuid(), orderId = Guid.NewGuid(), pieceId = Guid.NewGuid();
        var pickup = new Stop(Guid.NewGuid(), StopKind.Pickup, StopState.Pending, cargoId, null,
            TripTests.VisitAt(55.2, 37.2, now, spec.LatestEnd, 60), null);
        var delivery = new Stop(Guid.NewGuid(), StopKind.Delivery, StopState.Pending, cargoId, null,
            TripTests.VisitAt(55.5, 37.5, now, spec.LatestEnd, 60), null);
        var cargo = new CargoSnapshot(cargoId, 5, ports.Shipper, CargoState.Published, pickup.Visit, delivery.Visit,
            [new(pieceId, "Cuboid", new(1000, 1000, 1000), 25, 1, [Orientation.XYZ], false, null, true, null, [], [], true)],
            25, 1, new(2000, "RUB"), spec.LatestEnd);
        var proposal = await planner.BuildAsync(started, ports.Spec,
            [started.Plan!.Stops[0].Stop, pickup, delivery, original[1]], default);
        proposal = proposal with { Capacity = TripPlanner.Capacity(proposal, ports.Spec, [new(orderId, cargo)]) };
        var placement = new Placement(pieceId, 0, 0, 0, Orientation.XYZ);
        var packing = new PackingPlan("synthetic", "input",
            [new(new(pickup.Id, cargoId, pieceId, LoadOperation.Pickup), placement),
             new(new(delivery.Id, cargoId, pieceId, LoadOperation.Delivery), placement)]);
        var hash = WireJson.Sha256(PlanHashInput.Create(new(cargo.Version, started.Version, ports.Spec.Version,
            proposal.Route.ProviderRevision, packing.AlgorithmVersion), proposal, packing, [pickup.Id, delivery.Id]));
        var change = new TripChange(started.Id, started.Version, orderId, cargoId, ports.Spec.Version, proposal, packing, hash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ExecuteAsync(async ct =>
        {
            await assignment.ApplyAssignmentAsync(change, cargo, ct);
            throw new InvalidOperationException("Rollback after Trips.");
        }, default));
        Assert.False(await reader.HasCommitmentsAsync(ports.Vehicle, default));
        await scope.ExecuteAsync(async ct => { await assignment.ApplyAssignmentAsync(change, cargo, ct); return started; }, default);
        Assert.True(await reader.HasCommitmentsAsync(ports.Vehicle, default));
        var committed = (await reader.GetAsync(started.Id, ReadMode.Snapshot, default))!;
        Assert.Equal(orderId, committed.CurrentRoute.Stops[1].Stop.OrderId);
        var remaining = await replanner.WithoutOrderAsync(committed, ports.Spec, orderId, default);
        Assert.Equal(2, remaining.Route.Stops.Length);
        var removal = change with { ExpectedVersion = committed.Version, NextRoute = remaining.Route,
            NextPacking = remaining.Packing, PlanHash = remaining.PlanHash };
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ExecuteAsync(async ct =>
        {
            await assignment.RemoveAssignmentAsync(removal, ct);
            Assert.False(await reader.HasCommitmentsAsync(ports.Vehicle, ct));
            throw new InvalidOperationException("Rollback after removal.");
        }, default));

        Task<Trip> Complete(long version, Stop stop) => scope.ExecuteAsync(async ct =>
        {
            await lifecycle.CompleteStopAsync(started.Id, version, orderId, stop.Id, stop.Kind, now.AddMinutes(50), ct);
            return started;
        }, default);
        await Assert.ThrowsAsync<ContractFailure>(() => Complete(committed.Version, delivery));
        await Complete(committed.Version, pickup);
        var loaded = (await reader.GetAsync(started.Id, ReadMode.Snapshot, default))!;
        Assert.Equal(placement, Assert.Single(loaded.Onboard));
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        var path = $"{Trips}/{started.Id}/search-radius";
        int routeCalls = ports.RouteCalls;
        using var radius = await SendAsync(client, HttpMethod.Patch, path, ports.Driver,
            new { SearchRadiusKm = 500 }, version: loaded.Version);
        var active = await ReadAsync(radius, HttpStatusCode.OK);
        Assert.Equal(500, active.Input.SearchRadiusKm);
        Assert.Equal(routeCalls, ports.RouteCalls);
        var afterRadius = (await reader.GetAsync(started.Id, ReadMode.Snapshot, default))!;
        Assert.Equal(500_000, afterRadius.SearchRadiusMeters);
        Assert.Equal(WireJson.Sha256(loaded with { Version = afterRadius.Version, SearchRadiusMeters = 500_000 }),
            WireJson.Sha256(afterRadius));
        loaded = afterRadius;
        await Assert.ThrowsAsync<ContractFailure>(() => replanner.WithoutOrderAsync(loaded, ports.Spec, orderId, default));
        await Assert.ThrowsAsync<ContractFailure>(() => Complete(loaded.Version, pickup));
        await Complete(loaded.Version, delivery);
        Assert.Empty((await reader.GetAsync(started.Id, ReadMode.Snapshot, default))!.Onboard);
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TripsTestAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddHttpContextAccessor();
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddOpenApi(options => options.DescribeTrips("test"));
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
            Environment.GetEnvironmentVariable("WAYCARGO_TRIPS_TEST_POSTGRES")!));
        builder.Services.AddSingleton<TestPorts>();
        builder.Services.AddSingleton<IActorReader>(s => s.GetRequiredService<TestPorts>());
        builder.Services.AddSingleton<IVehicleReadService>(s => s.GetRequiredService<TestPorts>());
        builder.Services.AddSingleton<IDocumentReader>(s => s.GetRequiredService<TestPorts>());
        builder.Services.AddSingleton<ITripOrderStatusReader>(s => s.GetRequiredService<TestPorts>());
        builder.Services.AddSingleton<IRoutingProvider>(s => s.GetRequiredService<TestPorts>());
        builder.Services.AddSingleton<ILoadFeasibilityStrategy, EmptyPacking>();
        builder.Services.AddSingleton<ILoadPlanVerifier, EmptyPacking>();
        builder.Services.AddScoped<ICurrentActor, HttpActor>();
        builder.Services.AddScoped<TestScope>();
        builder.Services.AddScoped<ITripsPostgresScope>(s => s.GetRequiredService<TestScope>());
        builder.Services.AddScoped<ITripsCommandScope>(s => s.GetRequiredService<TestScope>());
        builder.Services.AddTrips();

        var app = builder.Build();
        var data = app.Services.GetRequiredService<NpgsqlDataSource>();
        await using var setup = data.CreateCommand("""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE EXTENSION IF NOT EXISTS btree_gist;
            CREATE SCHEMA IF NOT EXISTS trips_test;
            CREATE TABLE IF NOT EXISTS trips_test.requests (
              actor uuid, operation text, key text, hash text, response jsonb, PRIMARY KEY(actor,operation,key));
            CREATE TABLE IF NOT EXISTS trips_test.events (
              id uuid, version bigint, type text, PRIMARY KEY(id,version));
            """);
        await setup.ExecuteNonQueryAsync();
        using var database = app.Services.GetRequiredService<IDbContextFactory<TripsDbContext>>().CreateDbContext();
        await database.Database.MigrateAsync();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOpenApi();
        app.MapTrips();
        await app.StartAsync();
        return app;
    }

    private static async Task StatusAsync(HttpClient client, HttpMethod method, string path, Guid? actor,
        HttpStatusCode status, string? key = null, long? version = null)
    {
        using var response = await SendAsync(client, method, path, actor, key: key, version: version);
        Assert.Equal(status, response.StatusCode);
    }

    private static async Task<Trip> ReadAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<Trip>(WireJson.Options))!;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
        Guid? actor, object? body = null, string? key = null, long? version = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: WireJson.Options);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        if (version is not null) request.Headers.Add("If-Match", $"\"{version}\"");
        if (actor is not null) request.Headers.Add("X-Test-Actor", actor.ToString());
        return await client.SendAsync(request);
    }

    private sealed class HttpActor(IHttpContextAccessor context) : ICurrentActor
    {
        public Guid? UserId => Guid.TryParse(context.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? id : null;
    }

    private sealed class TripsTestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers["X-Test-Actor"], out var id))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, id.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
