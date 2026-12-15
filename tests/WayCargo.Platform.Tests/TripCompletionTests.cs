using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.Hosting.Messaging;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Tracking.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Platform.Tests;

public sealed partial class ApiCompositionTests
{
    [ApiCompositionFact]
    public async Task EarlyFinishPermitsDeliveredAndCancelledOrdersWithoutChangingThem()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        await using var app = await StartAsync(mail, certificate);
        using var client = CreateClient(app, certificate);
        await using var scope = app.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        await using var worker = await StartWorkerAsync();

        foreach (var target in new[] { OrderState.Delivered, OrderState.Cancelled })
        {
            var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
            var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
            var (cargo, trip) = SyntheticInput(Guid.Empty);
            Guid cargoId = await PublishCargoAsync(client, shipper, cargo);
            Guid tripId = await PrepareCompetingTripAsync(client, driver, admin, trip);
            string tripPath = Root + $"/trips/{tripId}";
            await EventuallyAsync(ct => ScalarAsync<bool>(database,
                "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", cargoId, ct));
            var (application, _) = await CreateApplicationAsync(client, cargoId, tripId, driver, "eligible-finish");
            using var approval = await SendAsync(client, HttpMethod.Post,
                Root + $"/transport-applications/{application}/approve", shipper.AccessToken,
                key: "approval", version: "\"1\"");
            Guid orderId = (await ReadAsync(approval, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            if (target == OrderState.Delivered)
            {
                await ReachDeliveredAsync(client, tripId, orderId, driver);
            }
            else
            {
                using var active = await SendAsync(client, HttpMethod.Post, tripPath + "/activate", driver.AccessToken,
                    key: "activate", version: "\"3\"");
                await ReadAsync(active, HttpStatusCode.OK);
                using var cancelled = await SendAsync(client, HttpMethod.Post, Root + $"/orders/{orderId}/cancel",
                    shipper.AccessToken, JsonContent.Create(new { reason = "Synthetic cancellation" }), "cancel", "\"1\"");
                Assert.Equal("Cancelled", (await ReadAsync(cancelled, HttpStatusCode.OK)).GetProperty("state").GetString());
            }

            using var before = await SendAsync(client, HttpMethod.Get, tripPath, driver.AccessToken);
            var activeTrip = (await ReadAsync(before, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
            using var finish = await SendAsync(client, HttpMethod.Post, tripPath + "/finish-early", driver.AccessToken,
                key: "finish-early", version: before.Headers.ETag!.Tag);
            var completed = (await ReadAsync(finish, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
            Assert.Equal(TripState.Completed, completed.State);
            Assert.True(completed.FinishedEarly);
            Assert.Equal(WireJson.Sha256(activeTrip.Plan), WireJson.Sha256(completed.Plan));
            Assert.Equal(activeTrip.Base, completed.Base);
            Assert.Equal(target.ToString(), await ScalarAsync<string>(database,
                "SELECT state FROM orders.orders WHERE id=$1", orderId, default));
        }
    }

    [ApiCompositionFact]
    public async Task EarlyFinishWinsAgainstApprovalAndStopsGpsBeforeEventsAreProcessed()
    {
        var mail = new Mailbox();
        using var certificate = CreateCertificate();
        int geoapifyCalls = 0;
        await using var app = await StartAsync(mail, certificate, onGeoapifyCall: () => Interlocked.Increment(ref geoapifyCalls));
        using var client = CreateClient(app, certificate);
        await using var scope = app.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var shipper = await RegisterAsync(client, mail, BusinessRole.Shipper);
        var driver = await RegisterAsync(client, mail, BusinessRole.Driver);
        var admin = await SignInAdministratorAsync(client, scope.ServiceProvider);
        var (cargo, trip) = SyntheticInput(Guid.Empty);
        Guid cargoId = await PublishCargoAsync(client, shipper, cargo);
        Guid tripId = await PrepareCompetingTripAsync(client, driver, admin, trip);
        var tripPath = Root + $"/trips/{tripId}";
        using var activated = await SendAsync(client, HttpMethod.Post, tripPath + "/activate", driver.AccessToken,
            key: "activate", version: "\"2\"");
        var active = (await ReadAsync(activated, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        var sample = new GpsSample(Guid.NewGuid(), DateTimeOffset.UtcNow, 54, 101.2, 5);
        using var gps = await SendGps(sample);
        await ReadAsync(gps, HttpStatusCode.OK);

        await using var worker = await StartWorkerAsync();
        await EventuallyAsync(ct => ScalarAsync<bool>(database,
            "SELECT published FROM matching.cargo_candidates WHERE cargo_id=$1", cargoId, ct));
        var (job, recommendation) = await ComputeRecommendationAsync(client, cargoId, tripId, driver, "early-finish");
        var pending = await SubmitRecommendationAsync(client, driver, recommendation, "early-finish");
        await worker.StopAsync();
        Assert.True(await ScalarAsync<bool>(database, """
            UPDATE matching.jobs SET state='Running', lease=gen_random_uuid(),
                lease_until=clock_timestamp()+interval '5 minutes'
            WHERE id=$1 AND state='Completed' RETURNING true
            """, job, default));

        var applicationPath = Root + $"/transport-applications/{pending}";
        await using var connection = await database.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var lockTrip = new NpgsqlCommand("SELECT 1 FROM trips.trips WHERE id=$1 FOR UPDATE", connection, transaction);
        lockTrip.Parameters.Add(new NpgsqlParameter { Value = tripId });
        Assert.Equal(1, await lockTrip.ExecuteScalarAsync());
        var finish = Finish();
        await EventuallyAsync(ct => WaitsForLock("%SELECT * FROM trips.trips WHERE%FOR UPDATE%", ct));
        var approve = SendAsync(client, HttpMethod.Post, applicationPath + "/approve", shipper.AccessToken,
            key: "racing-approval", version: "\"1\"");
        await EventuallyAsync(ct => WaitsForLock("%FROM identity.users u%FOR UPDATE OF u%", ct));
        int beforeFinish = Volatile.Read(ref geoapifyCalls);
        await transaction.CommitAsync();
        using var finished = await finish;
        var completed = (await ReadAsync(finished, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)!;
        using var rejected = await approve;
        await ReadAsync(rejected, HttpStatusCode.Conflict);
        Assert.Equal(beforeFinish, Volatile.Read(ref geoapifyCalls));
        Assert.Equal(TripState.Completed, completed.State);
        Assert.True(completed.FinishedEarly);
        Assert.NotNull(completed.CompletedAt);
        Assert.Equal(WireJson.Sha256(active.Plan), WireJson.Sha256(completed.Plan));
        Assert.Null(completed.Base);
        Assert.Equal(0L, await CountOrdersAsync(database, cargoId));
        using var replayed = await Finish();
        Assert.Equal(finished.Headers.ETag, replayed.Headers.ETag);
        Assert.Equal(WireJson.Sha256(completed),
            WireJson.Sha256((await ReadAsync(replayed, HttpStatusCode.OK)).Deserialize<Trip>(WireJson.Options)));

        using var refused = await SendGps(sample with { ClientSampleId = Guid.NewGuid() });
        await ReadAsync(refused, HttpStatusCode.Conflict);
        using var stillPending = await SendAsync(client, HttpMethod.Get, applicationPath, driver.AccessToken);
        Assert.Equal("Pending", (await ReadAsync(stillPending, HttpStatusCode.OK)).GetProperty("state").GetString());
        using var hidden = await SendAsync(client, HttpMethod.Get,
            Root + $"/matching-jobs/{job}/recommendations/{recommendation}", driver.AccessToken);
        await ReadAsync(hidden, HttpStatusCode.NotFound);

        await using var restarted = await StartWorkerAsync();
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT state='Invalidated' AND reason='TripCompleted'
            FROM orders.transport_applications WHERE id=$1
            """, pending, ct));
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT inputs_invalidated AND state='Failed' AND lease IS NULL FROM matching.jobs WHERE id=$1
            """, job, ct));

        const string completionEvent = """
            SELECT body FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='trip.completed.v1'
            """;
        var message = JsonSerializer.Deserialize<IntegrationEvent<TripChanged>>(
            (await ScalarAsync<string>(database, completionEvent, tripId, default))!, WireJson.Options)!;
        var publisher = scope.ServiceProvider.GetRequiredService<RabbitMqPublisher>();
        await publisher.PublishAsync(OutboxMessage.FromEvent(message), default);
        var duplicate = message with { EventId = Guid.NewGuid() };
        await publisher.PublishAsync(OutboxMessage.FromEvent(duplicate), default);
        await EventuallyAsync(ct => ScalarAsync<bool>(database, """
            SELECT EXISTS (SELECT 1 FROM platform.inbox WHERE event_id=$1 AND consumer='orders-trip-completion-v1')
            """, duplicate.EventId, ct));
        Assert.Equal(2L, await ScalarAsync<long>(database,
            "SELECT count(*) FROM orders.application_history WHERE application_id=$1", pending, default));
        Assert.Equal(1L, await ScalarAsync<long>(database, """
            SELECT count(*) FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='trip.completed.v1'
            """, tripId, default));

        Task<HttpResponseMessage> Finish() => SendAsync(client, HttpMethod.Post, tripPath + "/finish-early",
            driver.AccessToken, key: "finish-early", version: activated.Headers.ETag!.Tag);

        Task<HttpResponseMessage> SendGps(GpsSample point) => SendAsync(client, HttpMethod.Post,
            tripPath + "/gps/batches", driver.AccessToken, JsonContent.Create(new GpsBatch([point]), options: WireJson.Options));

        async Task<bool> WaitsForLock(string pattern, CancellationToken ct)
        {
            await using var command = database.CreateCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE wait_event_type='Lock' AND query LIKE $1)
                """);
            command.Parameters.Add(new NpgsqlParameter { Value = pattern });
            return (bool)(await command.ExecuteScalarAsync(ct))!;
        }
    }
}
