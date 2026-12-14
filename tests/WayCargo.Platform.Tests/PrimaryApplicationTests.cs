using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using MongoDB.Driver;

using Npgsql;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Hosting.Projections;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Presentation;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Platform.Tests;

public sealed partial class ApiCompositionTests
{
    [ApiCompositionFact]
    public async Task CancellingPrimaryOrderPreservesTheConfirmedAdditionalCargo()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate);
        using var client = CreateClient(app, certificate);
        await using var scope = app.Services.CreateAsyncScope();
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        var primaryShipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var extraShipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var vehicleId = await PrimaryVehicleAsync(client, driver, admin, "with-extra");
        var (form, trip) = SyntheticInput(vehicleId);
        var cargoId = await PublishCargoAsync(client, primaryShipper, form);
        PrimaryCargoRequest request = new(cargoId, vehicleId, trip.Stops[0].Visit.Place,
            trip.Departure.AddMinutes(15), trip.LatestEnd, []);
        var application = await PendingPrimaryAsync(client, driver, request, "primary");
        using var approved = await ApprovePrimaryAsync(client, primaryShipper, application, "primary");
        var order = await ReadAsync(approved, HttpStatusCode.Created);
        var tripId = order.GetProperty("tripId").GetGuid();
        var primaryOrderId = order.GetProperty("id").GetGuid();
        var tripPath = Root + $"/trips/{tripId}";
        var extraCargo = await PublishCargoAsync(client, extraShipper, form with
        {
            Pickup = form.Pickup with { Window = new(trip.Departure.AddMinutes(35), trip.Departure.AddHours(2)) },
            Delivery = form.Delivery with { Window = new(trip.Departure.AddHours(1), trip.LatestEnd) }
        });
        using var matched = await SendAsync(client, HttpMethod.Post, tripPath + $"/manual-recommendations/{extraCargo}",
            driver.AccessToken, key: "extra");
        var recommendation = (await ReadAsync(matched, HttpStatusCode.OK)).GetProperty("id").GetGuid();
        var additionalApplication = await SubmitRecommendationAsync(client, driver, recommendation, "extra");
        using var additional = await ApprovePrimaryAsync(client, extraShipper, additionalApplication, "extra");
        var additionalOrderId = (await ReadAsync(additional, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using var cancelled = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{primaryOrderId}/cancel",
            primaryShipper.AccessToken, JsonContent.Create(new { reason = "Changed plans" }), "cancel-with-extra", "\"1\"");
        Assert.Equal("Cancelled", (await ReadAsync(cancelled, HttpStatusCode.OK)).GetProperty("state").GetString());

        using var remaining = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        var saved = (await ReadAsync(remaining, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(TripState.Planned, saved.State);
        Assert.Equal(new TripSearchSettings(FinishMode: TripFinishMode.Flexible,
            MaxFinishDistanceKm: TripSearchSettings.DefaultFinishDistanceKm), saved.Input.GetSearchSettings());
        Assert.Equal(additionalOrderId, Assert.Single(saved.Commitments).OrderId);
        var affectedStops = saved.Plan!.Stops.Where(item => item.Stop.OrderId.HasValue).ToArray();
        Assert.Equal(2, affectedStops.Length);
        Assert.All(affectedStops, item => Assert.Equal(additionalOrderId, item.Stop.OrderId));
        using var additionalOrder = await SendAsync(client, HttpMethod.Get, Root + $"/orders/{additionalOrderId}", extraShipper.AccessToken);
        Assert.Equal("Confirmed", (await ReadAsync(additionalOrder, HttpStatusCode.OK)).GetProperty("order").GetProperty("state").GetString());
    }

    [ApiCompositionFact]
    public async Task PrimaryApprovalRollsBackOnOutboxFailureAndCancellationReleasesTheInterval()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate);
        using var client = CreateClient(app, certificate);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var vehicleId = await PrimaryVehicleAsync(client, driver, admin, "rollback");
        var (form, trip) = SyntheticInput(vehicleId);
        var cargoId = await PublishCargoAsync(client, shipper, form);
        PrimaryCargoRequest request = new(cargoId, vehicleId, trip.Stops[0].Visit.Place,
            trip.Departure.AddMinutes(15), trip.LatestEnd, []);
        var calculation = await CalculatePrimaryAsync(client, driver, request, "rollback");
        using var submission = await SubmitPrimaryAsync(client, driver, calculation.Id, "rollback");
        var applicationId = (await ReadAsync(submission, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await using (var fault = db.CreateCommand($"""
            CREATE FUNCTION platform.r042_fail_after_trip() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              RAISE EXCEPTION 'Injected failure after primary trip and order writes';
            END $$;
            CREATE TRIGGER r042_fail_after_trip BEFORE INSERT ON platform.outbox FOR EACH ROW
              WHEN (NEW.routing_key='application.approved.v1' AND NEW.aggregate_id='{applicationId:D}'::uuid)
              EXECUTE FUNCTION platform.r042_fail_after_trip();
            """))
            await fault.ExecuteNonQueryAsync();
        try
        {
            using var broken = await ApprovePrimaryAsync(client, shipper, applicationId, "rollback");
            await ReadAsync(broken, HttpStatusCode.ServiceUnavailable);
            Assert.Equal(0L, await CountOrdersAsync(db, cargoId));
            Assert.True(await ScalarAsync<bool>(db, "SELECT state='Published' FROM cargo.listings WHERE id=$1", cargoId, default));
            Assert.True(await ScalarAsync<bool>(db, """
                SELECT state='Pending' AND trip_id IS NULL FROM orders.transport_applications WHERE id=$1
                """, applicationId, default));
            Assert.False(await ScalarAsync<bool>(db, """
                SELECT EXISTS(SELECT 1 FROM trips.trips WHERE vehicle_id=$1)
                """, vehicleId, default));
            Assert.False(await ScalarAsync<bool>(db, """
                SELECT EXISTS(SELECT 1 FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='application.approved.v1')
                """, applicationId, default));
            Assert.False(await ScalarAsync<bool>(db, """
                SELECT EXISTS(SELECT 1 FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='cargo.assigned.v1')
                """, cargoId, default));
        }
        finally
        {
            await using var remove = db.CreateCommand("""
                DROP TRIGGER r042_fail_after_trip ON platform.outbox;
                DROP FUNCTION platform.r042_fail_after_trip();
                """);
            await remove.ExecuteNonQueryAsync();
        }

        using var approved = await ApprovePrimaryAsync(client, shipper, applicationId, "rollback");
        var order = await ReadAsync(approved, HttpStatusCode.Created);
        var tripId = order.GetProperty("tripId").GetGuid();
        var orderId = order.GetProperty("id").GetGuid();
        var availability = scope.ServiceProvider.GetRequiredService<ITripAvailabilityReader>();
        Assert.Equal(new(true, true), await availability.GetAsync(driver.Profile.Id, vehicleId,
            new(request.Departure, request.LatestEnd), default));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var cancelled = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{orderId}/cancel",
                shipper.AccessToken, JsonContent.Create(new { reason = "Changed plans" }), "cancel-primary", "\"1\"");
            Assert.Equal("Cancelled", (await ReadAsync(cancelled, HttpStatusCode.OK)).GetProperty("state").GetString());
        }
        Assert.Equal(new(false, false), await availability.GetAsync(driver.Profile.Id, vehicleId,
            new(request.Departure, request.LatestEnd), default));
        Assert.True(await ScalarAsync<bool>(db, """
            SELECT state='Cancelled' AND NOT has_commitments FROM trips.trips WHERE id=$1
            """, tripId, default));
        Assert.True(await ScalarAsync<bool>(db, "SELECT state='Published' FROM cargo.listings WHERE id=$1", cargoId, default));
    }

    [ApiCompositionFact]
    public async Task PrimaryApprovalsAndOrdinaryPlanningCompeteForTheSameDriver()
    {
        using var certificate = CreateCertificate();
        foreach (var race in new[] { "vehicle", "driver", "ordinary" })
        {
            var mail = new Mailbox();
            await using var app = await StartAsync(mail, certificate);
            using var client = CreateClient(app, certificate);
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
            var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
            var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
            var firstShipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
            var secondShipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
            var vehicleId = await PrimaryVehicleAsync(client, driver, admin, "first");
            var otherVehicle = race == "vehicle" ? vehicleId :
                await PrimaryVehicleAsync(client, driver, admin, "second", approveDriver: false);
            var (form, trip) = SyntheticInput(vehicleId);
            var cargoId = await PublishCargoAsync(client, firstShipper, form);
            var otherCargo = await PublishCargoAsync(client, secondShipper, form);
            PrimaryCargoRequest request = new(cargoId, vehicleId, trip.Stops[0].Visit.Place,
                trip.Departure.AddMinutes(15), trip.LatestEnd, []);
            var first = await PendingPrimaryAsync(client, driver, request, "first");
            Func<Task<HttpResponseMessage>> competitor;
            if (race == "ordinary")
            {
                using var draft = await SendAsync(client, HttpMethod.Post, Root + "/trips", driver.AccessToken,
                    JsonContent.Create(trip with { VehicleId = otherVehicle }, options: WireJson.Options), "ordinary");
                var draftId = (await ReadAsync(draft, HttpStatusCode.Created)).GetProperty("id").GetGuid();
                competitor = () => SendAsync(client, HttpMethod.Post, Root + $"/trips/{draftId}/plan", driver.AccessToken,
                    key: "ordinary", version: "\"1\"");
            }
            else
            {
                var second = await PendingPrimaryAsync(client, driver, request with { VehicleId = otherVehicle, CargoId = otherCargo }, "second");
                competitor = () => ApprovePrimaryAsync(client, secondShipper, second, "second");
            }

            await using var gate = await db.OpenConnectionAsync();
            await using var gateTransaction = await gate.BeginTransactionAsync();
            await using var hold = new NpgsqlCommand("SELECT id FROM identity.users WHERE id=$1 FOR UPDATE", gate, gateTransaction);
            hold.Parameters.Add(new NpgsqlParameter { Value = driver.Profile.Id });
            Assert.Equal(driver.Profile.Id, await hold.ExecuteScalarAsync());
            var firstApproval = ApprovePrimaryAsync(client, firstShipper, first, "first");
            // Wait for the first revalidator to release its compute slot and enter its write transaction.
            await WaitForBlockedSessionsAsync(1);
            var competingRequest = competitor();
            await WaitForBlockedSessionsAsync(2);
            await gateTransaction.CommitAsync();
            var outcomes = await Task.WhenAll(firstApproval, competingRequest);
            using var successful = Assert.Single(outcomes, response => response.IsSuccessStatusCode);
            using var conflict = Assert.Single(outcomes, response => !response.IsSuccessStatusCode);
            var problem = await ReadAsync(conflict, HttpStatusCode.Conflict);
            Assert.Contains(problem.GetProperty("code").GetString(), new[] { "VehicleBusy", "DriverBusy", "StateConflict" });
            Assert.Equal(1L, await ScalarAsync<long>(db, """
                SELECT count(*) FROM trips.trips WHERE driver_id=$1 AND state='Planned'
                """, driver.Profile.Id, default));
            Assert.Equal(race == "ordinary" && successful == outcomes[1] ? 0 : 1,
                await CountOrdersAsync(db, cargoId) + await CountOrdersAsync(db, otherCargo));

            Task WaitForBlockedSessionsAsync(int sessions) => EventuallyAsync(async ct =>
            {
                await using var waiting = db.CreateCommand("""
                    WITH RECURSIVE blocked(pid) AS (
                      SELECT $1::integer
                      UNION
                      SELECT a.pid FROM pg_stat_activity a JOIN blocked b ON b.pid=ANY(pg_blocking_pids(a.pid))
                      WHERE a.wait_event_type='Lock'
                    ) SELECT count(*) >= $2+1 FROM blocked
                    """);
                waiting.Parameters.Add(new NpgsqlParameter { Value = gate.ProcessID });
                waiting.Parameters.Add(new NpgsqlParameter { Value = sessions });
                return await waiting.ExecuteScalarAsync(ct) is true;
            });
        }
    }

    [ApiCompositionFact]
    public async Task PrimaryApprovalSurvivesCalculationExpiryAndCommitsOnceWithNotifications()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate);
        using var client = CreateClient(app, certificate);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var first = await RegisterAsync(client, mail, BusinessRole.Driver);
        var second = await RegisterAsync(client, mail, BusinessRole.Driver);
        var (form, trip) = SyntheticInput(Guid.Empty);
        var cargoId = await PublishCargoAsync(client, shipper, form);
        var firstVehicle = await PrimaryVehicleAsync(client, first, admin, "first");
        var secondVehicle = await PrimaryVehicleAsync(client, second, admin, "second");
        var departure = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddSeconds(25);
        PrimaryCargoRequest request = new(cargoId, firstVehicle, trip.Stops[0].Visit.Place, departure, trip.LatestEnd, [],
            new(10, 50, 5, 60, 0), new(120, 80_000, 5_400, 900, TripFinishMode.Fixed,
                TripSearchSettings.DefaultFinishDistanceKm));
        var plan = await CalculatePrimaryAsync(client, first, request, "primary");
        Assert.Equal(request.SearchSettings, plan.Request.SearchSettings);
        var rival = await CalculatePrimaryAsync(client, second, request with { VehicleId = secondVehicle }, "primary");
        using var foreign = await SubmitPrimaryAsync(client, second, plan.Id, "foreign");
        await ReadAsync(foreign, HttpStatusCode.NotFound);
        using var created = await SubmitPrimaryAsync(client, first, plan.Id, "first");
        var view = await ReadAsync(created, HttpStatusCode.Created);
        var firstId = view.GetProperty("id").GetGuid();
        Assert.Equal(JsonValueKind.Null, view.GetProperty("tripId").ValueKind);
        Assert.Equal(firstVehicle, view.GetProperty("primary").GetProperty("vehicleId").GetGuid());
        using var duplicate = await SubmitPrimaryAsync(client, first, plan.Id, "different-key");
        await ReadAsync(duplicate, HttpStatusCode.Conflict);
        using var contender = await SubmitPrimaryAsync(client, second, rival.Id, "second");
        var rivalId = (await ReadAsync(contender, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        Assert.Equal(0L, await CountOrdersAsync(db, cargoId));
        Assert.True(await ScalarAsync<bool>(db, """
            SELECT state='Published' FROM cargo.listings WHERE id=$1
            """, cargoId, default));
        var availability = scope.ServiceProvider.GetRequiredService<ITripAvailabilityReader>();
        Assert.Equal(new(false, false), await availability.GetAsync(first.Profile.Id, firstVehicle,
            new(departure, trip.LatestEnd), default));
        foreach (var actor in new[] { first, shipper })
        {
            using var pending = await SendAsync(client, HttpMethod.Get, ApplicationPath(firstId), actor.AccessToken);
            Assert.Equal(JsonValueKind.Null, (await ReadAsync(pending, HttpStatusCode.OK)).GetProperty("tripId").ValueKind);
        }

        await using (var age = db.CreateCommand("""
            WITH aged AS (
              UPDATE orders.transport_applications
              SET primary_submitted=jsonb_set(
                jsonb_set((primary_submitted #- '{proposedRoute,metrics}' #- '{economics,details}') - 'totalSeconds',
                  '{validUntil}', to_jsonb('2020-01-01T00:00:00Z'::text)),
                '{proposedRoute,stops}', (
                  SELECT jsonb_agg(item - 'timing' ORDER BY index)
                  FROM jsonb_array_elements(primary_submitted#>'{proposedRoute,stops}') WITH ORDINALITY AS stops(item,index)
                ))
              WHERE id IN ($1,$2) RETURNING id
            )
            UPDATE matching.primary_cargo_calculations SET valid_until='2020-01-01T00:00:00Z',
              snapshot=jsonb_set(snapshot,'{validUntil}',to_jsonb('2020-01-01T00:00:00Z'::text)) WHERE id IN ($3,$4)
              AND (SELECT count(*) FROM aged)=2
            """))
        {
            age.Parameters.Add(new NpgsqlParameter { Value = firstId });
            age.Parameters.Add(new NpgsqlParameter { Value = rivalId });
            age.Parameters.Add(new NpgsqlParameter { Value = plan.Id });
            age.Parameters.Add(new NpgsqlParameter { Value = rival.Id });
            Assert.Equal(2, await age.ExecuteNonQueryAsync());
        }
        using var expired = await SubmitPrimaryAsync(client, first, plan.Id, "expired");
        Assert.Equal("Expired", (await ReadAsync(expired, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        using var replayed = await SubmitPrimaryAsync(client, first, plan.Id, "first");
        Assert.Equal(view.GetRawText(), (await ReadAsync(replayed, HttpStatusCode.Created)).GetRawText());

        var results = await Task.WhenAll(ApprovePrimaryAsync(client, shipper, firstId, "first"),
            ApprovePrimaryAsync(client, shipper, rivalId, "second"));
        using var winner = Assert.Single(results, response => response.StatusCode == HttpStatusCode.Created);
        using var loser = Assert.Single(results, response => response.StatusCode != HttpStatusCode.Created);
        Assert.Contains(loser.StatusCode, new[] { HttpStatusCode.Conflict, HttpStatusCode.PreconditionFailed });
        var won = await ReadAsync(winner, HttpStatusCode.Created);
        var wonFirst = winner == results[0];
        var driver = wonFirst ? first : second;
        var calculated = wonFirst ? plan : rival;
        var orderId = won.GetProperty("id").GetGuid();
        var tripId = won.GetProperty("tripId").GetGuid();
        var applicationId = wonFirst ? firstId : rivalId;
        using var replay = await ApprovePrimaryAsync(client, shipper, applicationId, wonFirst ? "first" : "second");
        Assert.Equal(won.GetRawText(), (await ReadAsync(replay, HttpStatusCode.Created)).GetRawText());
        Assert.Equal(1L, await CountOrdersAsync(db, cargoId));
        Assert.True(await ScalarAsync<bool>(db, "SELECT state='Assigned' FROM cargo.listings WHERE id=$1", cargoId, default));
        Assert.True(await ScalarAsync<bool>(db, """
            SELECT state='Invalidated' AND trip_id IS NULL FROM orders.transport_applications WHERE id=$1
            """, wonFirst ? rivalId : firstId, default));
        var tripPath = Root + $"/trips/{tripId}";
        using var persisted = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
        var saved = (await ReadAsync(persisted, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(orderId, saved.PrimaryOrderId);
        Assert.Equal(TripState.Planned, saved.State);
        Assert.Equal(departure, saved.Input.Departure);
        Assert.Equal(trip.LatestEnd, saved.Input.LatestEnd);
        Assert.Equal(request.Costs, saved.Input.Costs);
        Assert.Equal(request.SearchSettings, saved.Input.GetSearchSettings());
        Assert.Equal(new Leg(0, 0), saved.Plan!.Route.Legs[^1]);
        Assert.Equal(calculated.ProposedRoute.Stops.Select(item => item.Stop.Id), saved.Plan.Stops.Select(item => item.Stop.Id));
        Assert.Equal(calculated.ProposedRoute.Stops.Select(item => (item.Arrival, item.Departure)),
            saved.Plan.Stops.Select(item => (item.Arrival, item.Departure)));
        Assert.Equal(WireJson.Sha256(calculated.ProposedRoute.Route), WireJson.Sha256(saved.Plan.Route));
        Assert.Equal(WireJson.Sha256(calculated.Packing), WireJson.Sha256(saved.Packing));
        Assert.Equal(orderId, Assert.Single(saved.Commitments).OrderId);
        Assert.Equal(orderId, saved.Plan.Stops[1].Stop.OrderId);
        Assert.Equal(orderId, saved.Plan.Stops[2].Stop.OrderId);
        var waypoint = new StopInput(null, StopKind.Waypoint, saved.Input.Stops[0].Visit);
        using var edit = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            JsonContent.Create(saved.Input with { Stops = saved.Input.Stops.Insert(1, waypoint) }, options: WireJson.Options),
            version: persisted.Headers.ETag!.Tag);
        var edited = (await ReadAsync(edit, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        Assert.Equal(saved.Plan.Stops[^2].Stop, edited.Plan!.Stops[^2].Stop);
        Assert.Equal(new Leg(0, 0), edited.Plan.Route.Legs[^1]);
        Assert.Equal(WireJson.Sha256(saved.Packing), WireJson.Sha256(edited.Packing));
        using var removeWaypoint = await SendAsync(client, HttpMethod.Patch, tripPath, driver.AccessToken,
            JsonContent.Create(saved.Input, options: WireJson.Options), version: edit.Headers.ETag!.Tag);
        await ReadAsync(removeWaypoint, HttpStatusCode.OK);
        await using var worker = await StartWorkerAsync();
        await EventuallyAsync(ct => ScalarAsync<bool>(db, """
            SELECT count(DISTINCT n.recipient_id)=2 FROM notifications.notifications n
            JOIN platform.outbox o ON n.event_id=o.message_id
            WHERE o.aggregate_id=$1 AND o.routing_key='application.submitted.v2' AND o.published_at IS NOT NULL
            """, applicationId, ct));
        await EventuallyAsync(ct => ScalarAsync<bool>(db, """
            SELECT count(DISTINCT n.recipient_id)=2 FROM notifications.notifications n
            JOIN platform.outbox o ON n.event_id=o.message_id
            WHERE o.aggregate_id=$1 AND o.routing_key='order.confirmed.v1' AND o.published_at IS NOT NULL
            """, orderId, ct));

        var untilDeparture = departure - DateTimeOffset.UtcNow;
        if (untilDeparture > TimeSpan.Zero) await Task.Delay(untilDeparture);
        var (_, deliveryTag, _) = await ReachDeliveredAsync(client, tripId, orderId, driver);
        using var closed = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{orderId}/close", shipper.AccessToken,
            key: "close-primary", version: deliveryTag);
        Assert.Equal("Closed", (await ReadAsync(closed, HttpStatusCode.OK)).GetProperty("state").GetString());
        var orderHistory = scope.ServiceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<OrderHistoryDocument>(MongoReadModels.HistoryCollection);
        await EventuallyAsync(ct => orderHistory.Find(entry => entry.OrderId == orderId && entry.State == OrderState.Closed).AnyAsync(ct));
        foreach (var actor in new[] { shipper, driver })
        {
            using var review = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{orderId}/review", actor.AccessToken,
                JsonContent.Create(new { rating = 5, comment = "Synthetic review" }), "primary-review");
            await ReadAsync(review, HttpStatusCode.Created);
        }
    }

    private static async Task<Guid> PrimaryVehicleAsync(HttpClient client, SessionResponse driver, SessionResponse admin,
        string key, bool approveDriver = true)
    {
        using var vehicle = await SendAsync(client, HttpMethod.Post, Vehicles, driver.AccessToken, Json(Spec), key);
        var id = (await ReadAsync(vehicle, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        if (approveDriver) await ApproveDocumentAsync(client, driver, admin, "DriverLicense", driver.Profile.Id);
        await ApproveDocumentAsync(client, driver, admin, "VehicleDocument", id);
        return id;
    }

    private static async Task<PrimaryCargoCalculation> CalculatePrimaryAsync(HttpClient client, SessionResponse driver,
        PrimaryCargoRequest request, string key)
    {
        using var created = await SendAsync(client, HttpMethod.Post, Root + "/primary-cargo-calculations", driver.AccessToken,
            JsonContent.Create(request, options: WireJson.Options), key);
        var id = (await ReadAsync(created, HttpStatusCode.OK)).GetProperty("id").GetGuid();
        using var result = await SendAsync(client, HttpMethod.Get, Root + $"/primary-cargo-calculations/{id}", driver.AccessToken);
        return (await ReadAsync(result, HttpStatusCode.OK)).Deserialize<PrimaryCargoCalculation>(WireJson.Options)!;
    }

    private static string ApplicationPath(Guid id) => Root + $"/transport-applications/{id}";

    private static async Task<Guid> PendingPrimaryAsync(HttpClient client, SessionResponse driver,
        PrimaryCargoRequest request, string key)
    {
        var calculation = await CalculatePrimaryAsync(client, driver, request, key);
        using var response = await SubmitPrimaryAsync(client, driver, calculation.Id, key);
        return (await ReadAsync(response, HttpStatusCode.Created)).GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> SubmitPrimaryAsync(HttpClient client, SessionResponse driver, Guid id, string key) =>
        SendAsync(client, HttpMethod.Post, Root + "/transport-applications", driver.AccessToken,
            JsonContent.Create(new { primaryCalculationId = id }), key);

    private static Task<HttpResponseMessage> ApprovePrimaryAsync(HttpClient client, SessionResponse shipper, Guid id, string key) =>
        SendAsync(client, HttpMethod.Post, ApplicationPath(id) + "/approve", shipper.AccessToken, key: key, version: "\"1\"");
}
