using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Application;
using WayCargo.Orders.Contracts.V1;
using WayCargo.TestKit;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Orders.Tests;

public sealed class PostgresOrderLifecycleTests(OrdersDatabase fixture) : IClassFixture<OrdersDatabase>
{
    [PostgresFact]
    public async Task LifecycleChecksStopOrderEvidenceRolesAndReplay()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var (order, pickup, delivery) = await Prepare(scenario);
        var driver = order.DriverId;
        await Refused(() => Move(scenario, order, driver, OrderState.InTransit), ErrorCodes.StateConflict);
        await Refused(() => Move(scenario, order, driver, OrderState.Loaded, delivery), ErrorCodes.StateConflict);
        await Refused(() => Move(scenario, order, order.ShipperId, OrderState.Loaded, pickup), ErrorCodes.Forbidden);
        var loaded = await Move(scenario, order, driver, OrderState.Loaded, pickup, key: "load");
        Assert.Equal(loaded, await Move(scenario, order, driver, OrderState.Loaded, pickup, key: "load"));
        await Refused(() => Move(scenario, loaded, driver, OrderState.Loaded, pickup), ErrorCodes.StateConflict);
        await Refused(() => Move(scenario, loaded, driver, OrderState.Cancelled, reason: "Changed plans"), ErrorCodes.StateConflict);
        var moving = await Move(scenario, loaded, driver, OrderState.InTransit);
        var evidence = Guid.NewGuid();
        await scenario.Seed(evidence, new DocumentSnapshot(evidence, 1, driver, Guid.NewGuid(),
            DocumentPurpose.DeliveryEvidence, DocumentState.Available));
        await Refused(() => Move(scenario, moving, driver, OrderState.Delivered, delivery, evidence), ErrorCodes.NotFound);
        await scenario.Seed(evidence, new DocumentSnapshot(evidence, 2, driver, order.Id,
            DocumentPurpose.DeliveryEvidence, DocumentState.Available));
        var delivered = await Move(scenario, moving, driver, OrderState.Delivered, delivery, evidence, key: "deliver");
        Assert.Equal(delivered, await Move(scenario, moving, driver, OrderState.Delivered, delivery, evidence, key: "deliver"));
        await Refused(() => Move(scenario, delivered, driver, OrderState.Delivered, delivery, evidence), ErrorCodes.StateConflict);
        Assert.NotNull(await Window(scenario, order));
        var deliveredView = await scenario.As(order.ShipperId, sp => sp.GetRequiredService<OrderAccess>()
            .DetailAsync(order.Id, false, default));
        Assert.Equal("driver@waycargo.test", deliveredView.Contact?.Email);
        var closed = await Move(scenario, delivered, order.ShipperId, OrderState.Closed);
        Assert.Equal(OrderState.Closed, closed.State);
        foreach (var participant in new[] { order.DriverId, order.ShipperId })
        {
            var closedView = await scenario.As(participant, sp => sp.GetRequiredService<OrderAccess>()
                .DetailAsync(order.Id, false, default));
            Assert.NotNull(closedView.Contact);
            Assert.Null(closedView.Contact.Phone);
            Assert.Null(closedView.Contact.Email);
        }
        Assert.Null(await Window(scenario, order));
        Assert.Equal(CargoState.Completed, (await scenario.Read<CargoSnapshot>(order.CargoId)).State);
        var trip = await scenario.Read<TripSnapshot>(order.TripId);
        Assert.All(trip.CurrentRoute.Stops, stop => Assert.NotNull(stop.Stop.ActualAt));
        var history = await scenario.As(order.DriverId, sp => sp.GetRequiredService<OrderAccess>()
            .HistoryAsync(order.Id, 0, 10, false, default));
        Assert.Equal(new[] { OrderState.Confirmed, OrderState.Loaded, OrderState.InTransit, OrderState.Delivered, OrderState.Closed },
            history.Select(entry => entry.State));
        Assert.Equal(5L, await scenario.Database.ScalarAsync<long>(
            "SELECT count(*) FROM platform.outbox WHERE aggregate_id=$1", order.Id));
    }

    [PostgresFact]
    public async Task CancellationPreservesOtherCommitmentsAndRollsBackAfterEitherWrite()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var (order, _, _) = await Prepare(scenario);
        var extra = scenario.Cargo with { Id = Guid.NewGuid() };
        var trip = await scenario.Read<TripSnapshot>(order.TripId);
        var extraStop = trip.CurrentRoute.Stops[1] with { Stop = trip.CurrentRoute.Stops[1].Stop with
            { Id = Guid.NewGuid(), OrderId = Guid.NewGuid(), CargoId = extra.Id } };
        await scenario.Seed(trip.Id, trip with { Commitments = trip.Commitments.Add(extra),
            CurrentRoute = trip.CurrentRoute with { Stops = trip.CurrentRoute.Stops.Add(extraStop) } });

        scenario.BeforeRecalculate = async _ => await scenario.Seed(trip.Id,
            (await scenario.Read<TripSnapshot>(trip.Id)) with { Version = trip.Version + 1 });
        await Refused(() => Move(scenario, order, order.DriverId, OrderState.Cancelled, reason: "Changed"), ErrorCodes.StaleVersion);
        scenario.BeforeRecalculate = null;

        foreach (bool cargoFailure in new[] { false, true })
        {
            scenario.FailAfterCargo = cargoFailure;
            scenario.FailAfterTrip = !cargoFailure;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Move(scenario, order, order.ShipperId, OrderState.Cancelled, reason: "Changed", key: "cancel"));
            Assert.Equal(2, (await scenario.Read<TripSnapshot>(trip.Id)).Commitments.Length);
            Assert.Equal(CargoState.Assigned, (await scenario.Read<CargoSnapshot>(order.CargoId)).State);
            Assert.Equal(order, await Read(scenario, order));
        }
        scenario.FailAfterCargo = scenario.FailAfterTrip = false;
        // Force a failure after Orders, Cargo, Trips and order history have all been written.
        await scenario.Database.ScalarAsync<object>("""
            ALTER TABLE platform.outbox ADD CONSTRAINT test_reject_cancellation
                CHECK (routing_key <> 'order.cancelled.v1') NOT VALID
            """);
        try
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                Move(scenario, order, order.ShipperId, OrderState.Cancelled, reason: "Changed", key: "cancel"));
            Assert.Equal("test_reject_cancellation", failure.ConstraintName);
            Assert.Equal(order, await Read(scenario, order));
            Assert.Equal(CargoState.Assigned, (await scenario.Read<CargoSnapshot>(order.CargoId)).State);
            Assert.Equal(2, (await scenario.Read<TripSnapshot>(trip.Id)).Commitments.Length);
            Assert.Equal(1L, await scenario.Database.ScalarAsync<long>(
                "SELECT count(*) FROM orders.order_history WHERE order_id=$1", order.Id));
        }
        finally
        {
            await scenario.Database.ScalarAsync<object>("ALTER TABLE platform.outbox DROP CONSTRAINT test_reject_cancellation");
        }
        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Move(scenario, order, order.ShipperId, OrderState.Cancelled, reason: "Changed", key: "cancel")));
        var cancelled = responses[0];
        Assert.Equal(cancelled, responses[1]);
        Assert.Equal(OrderState.Cancelled, cancelled.State);
        var remaining = await scenario.Read<TripSnapshot>(trip.Id);
        Assert.Equal(extra.Id, Assert.Single(remaining.Commitments).Id);
        Assert.Equal(extraStop, Assert.Single(remaining.CurrentRoute.Stops));
        Assert.Equal(CargoState.Published, (await scenario.Read<CargoSnapshot>(order.CargoId)).State);
        Assert.Equal(1L, await scenario.Database.ScalarAsync<long>(
            "SELECT count(*) FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='order.cancelled.v1'", order.Id));
        Assert.Null(await Window(scenario, order));
    }

    [PostgresFact]
    public async Task TrackingRequiresBothEnabledParticipantsAndActiveTrip()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var (order, _, _) = await Prepare(scenario);
        Assert.Equal(order.ConfirmedAt, (await Window(scenario, order))!.Start);
        var outsider = scenario.Second.Terms.DriverId;
        Assert.Null(await scenario.As(outsider, sp => sp.GetRequiredService<ITrackingAccessPolicy>()
            .GetVisibleWindowAsync(order.Id, outsider, default)));
        await Refused(() => scenario.As(outsider, sp => sp.GetRequiredService<OrderAccess>()
            .DetailAsync(order.Id, false, default)), ErrorCodes.NotFound);
        await scenario.Seed(order.DriverId, new ActorSnapshot(order.DriverId, 2, false, true, [BusinessRole.Driver]));
        Assert.Null(await Window(scenario, order));
        await scenario.Seed(order.DriverId, new ActorSnapshot(order.DriverId, 3, true, true, [BusinessRole.Driver]));
        Assert.NotNull(await Window(scenario, order));
        var trip = await scenario.Read<TripSnapshot>(order.TripId);
        var plannedEnd = order.ConfirmedAt.AddMinutes(-1);
        await scenario.Seed(trip.Id, trip with { LatestEnd = plannedEnd });
        var overdueWindow = await Window(scenario, order);
        Assert.NotNull(overdueWindow);
        Assert.Equal(order.ConfirmedAt, overdueWindow.Start);
        Assert.True(overdueWindow.End > plannedEnd);
        await scenario.Seed(trip.Id, trip with { State = TripState.Completed });
        Assert.Null(await Window(scenario, order));
    }

    [PostgresFact]
    public async Task DisputeWinsAgainstWaitingWorkerAndConcurrentWorkersCloseOnceAfterResolution()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var (order, pickup, delivery) = await Prepare(scenario);
        var loaded = await Move(scenario, order, order.DriverId, OrderState.Loaded, pickup);
        var moving = await Move(scenario, loaded, order.DriverId, OrderState.InTransit);
        var evidence = Guid.NewGuid();
        await scenario.Seed(evidence, new DocumentSnapshot(evidence, 1, order.DriverId, order.Id,
            DocumentPurpose.DeliveryEvidence, DocumentState.Available));
        var delivered = await Move(scenario, moving, order.DriverId, OrderState.Delivered, delivery, evidence);
        Assert.Equal(0, await Sweep(scenario));
        // Age the delivered row without waiting 72 hours. Production writes both fields together.
        await scenario.Database.ScalarAsync<object>("""
            UPDATE orders.orders SET auto_close_at=statement_timestamp(),
                snapshot=jsonb_set(snapshot,'{deliveredAt}',to_jsonb($2::text))
            WHERE id=$1
            """, order.Id, DateTime.UtcNow.AddHours(-73).ToString("O", System.Globalization.CultureInfo.InvariantCulture));

        var disputeWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispute = Dispute(scenario, delivered, true, async () =>
        {
            disputeWritten.SetResult();
            await releaseDispute.Task.WaitAsync(TimeSpan.FromSeconds(15));
        });
        // Surface a setup failure directly instead of timing out waiting for a signal it cannot send.
        await await Task.WhenAny(disputeWritten.Task, dispute).WaitAsync(TimeSpan.FromSeconds(15));
        var worker = Sweep(scenario);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await scenario.Database.ScalarAsync<long>("""
                SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock'
                    AND query LIKE '%orders.orders%FOR UPDATE%'
                """) == 0) await Task.Delay(20, timeout.Token);
        }
        finally { releaseDispute.TrySetResult(); }
        await dispute;
        Assert.Equal(0, await worker);
        Assert.Equal(OrderState.Delivered, (await Read(scenario, order))!.State);
        await Refused(() => Dispute(scenario, delivered, false), ErrorCodes.StaleVersion);
        var disputed = (await Read(scenario, order))!;
        await Dispute(scenario, disputed, false);
        var workers = await Task.WhenAll(Sweep(scenario), Sweep(scenario));
        Assert.Equal(1, workers.Sum());
        Assert.Equal(OrderState.Closed, (await Read(scenario, order))!.State);
        Assert.Equal(1L, await scenario.Database.ScalarAsync<long>(
            "SELECT count(*) FROM orders.order_history WHERE order_id=$1 AND state='Closed' AND actor_id IS NULL", order.Id));
        await Refused(async () => await Dispute(scenario, (await Read(scenario, order))!, true), ErrorCodes.StateConflict);
    }

    internal static async Task<(OrderAccessSnapshot Order, Guid Pickup, Guid Delivery)> Prepare(Scenario scenario)
    {
        var application = (await scenario.Submit(scenario.First)).Application!;
        var order = (await scenario.Approve(application.Id)).Order!;
        var trip = await scenario.Read<TripSnapshot>(order.TripId);
        var pickup = Guid.NewGuid();
        var delivery = Guid.NewGuid();
        TimedStop Stop(Guid id, StopKind kind) => new(new(id, kind, StopState.Pending, order.CargoId, order.Id,
            scenario.Cargo.Pickup, null), order.ConfirmedAt, order.ConfirmedAt);
        await scenario.Seed(trip.Id, trip with { State = TripState.Active,
            CurrentRoute = trip.CurrentRoute with { Stops = [Stop(pickup, StopKind.Pickup), Stop(delivery, StopKind.Delivery)] } });
        return (order, pickup, delivery);
    }

    internal static Task<OrderAccessSnapshot> Move(Scenario scenario, OrderAccessSnapshot order, Guid actor,
        OrderState target, Guid? stop = null, Guid? evidence = null, string? reason = null, string? key = null) =>
        scenario.As(actor, sp => sp.GetRequiredService<OrderLifecycle>().MoveAsync(new(order.Id, target, stop, evidence, reason),
            version => version == order.Version ? null : new(ErrorCodes.PreconditionFailed),
            Scenario.Request(actor, "order-" + target, key, order.Id.ToString()), default));

    private static Task<OrderAccessSnapshot?> Read(Scenario scenario, OrderAccessSnapshot order) =>
        scenario.As(order.ShipperId, sp => sp.GetRequiredService<IOrderReadService>().GetAsync(order.Id, ReadMode.Snapshot, default));

    private static Task<WayCargo.BuildingBlocks.Domain.Window?> Window(Scenario scenario, OrderAccessSnapshot order) =>
        scenario.As(order.ShipperId, sp => sp.GetRequiredService<ITrackingAccessPolicy>()
            .GetVisibleWindowAsync(order.Id, order.ShipperId, default));

    internal static Task<int> Sweep(Scenario scenario) =>
        scenario.As(scenario.Shipper, sp => sp.GetRequiredService<OrderLifecycle>().SweepAsync(default));

    private static Task Dispute(Scenario scenario, OrderAccessSnapshot order, bool open, Func<Task>? after = null) =>
        scenario.As(order.ShipperId, sp => sp.GetRequiredService<IOrdersScope>().ExecuteAsync(async ct =>
        {
            await sp.GetRequiredService<IOrderDisputePort>().SetOpenDisputeAsync(order.Id, order.Version, open, ct);
            if (after is not null) await after();
            return true;
        }, default));

    private static async Task Refused(Func<Task> work, string code) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<ContractFailure>(work)).Code);
}
