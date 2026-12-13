using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Orders.Application;

public sealed record MoveOrder(Guid Id, OrderState Target, Guid? StopId = null, Guid? EvidenceId = null, string? Reason = null);

public sealed class OrderLifecycle(OrderAccess access, IOrderStore store, IOrdersScope scope, OrdersEvents events,
    ICargoReadService cargo, ICargoAssignmentPort assignments, ITripSnapshotReader trips, IVehicleReadService vehicles,
    ITripReplanner replanner, ITripPlanPort plans, ITripOrderLifecyclePort stops, IDocumentReader documents,
    OrdersSettings settings, IInitialTripPort initialTrips)
    : IOrderDisputePort
{
    private sealed record CancellationPlan(long TripVersion, long VehicleVersion, long CargoVersion, TripChange? Change);

    public async Task<OrderAccessSnapshot> MoveAsync(MoveOrder command, Func<long, Error?> checkVersion,
        OrdersRequest request, CancellationToken ct)
    {
        if (command.Target is not (OrderState.Cancelled or OrderState.Loaded or OrderState.InTransit or OrderState.Delivered or OrderState.Closed) ||
            command.Target == OrderState.Cancelled && (string.IsNullOrWhiteSpace(command.Reason) || command.Reason.Length > 1000) ||
            command.Target is OrderState.Loaded or OrderState.Delivered && command.StopId.GetValueOrDefault() == Guid.Empty ||
            command.Target == OrderState.Delivered && command.EvidenceId.GetValueOrDefault() == Guid.Empty)
            throw new ContractFailure(ErrorCodes.InvalidInput, command.Id);

        var actor = await access.CurrentAsync(ReadMode.Snapshot, ct);
        if (actor.Id != request.ActorId) throw new ContractFailure(ErrorCodes.Forbidden);
        var hint = await ReadRequiredAsync(command.Id, ReadMode.Snapshot, ct);
        RequireAuthority(hint, actor, command.Target);
        if (await scope.FindAsync(request, ct) is { } cached) return Replay(request, cached);
        CheckVersion(hint, checkVersion);
        CancellationPlan? proposal = null;
        if (command.Target == OrderState.Cancelled)
        {
            try
            {
                proposal = await PlanCancellationAsync(hint, ct);
            }
            catch (ContractFailure)
            {
                // A concurrent retry can commit between the first key lookup and the plan's snapshot reads.
                if (await scope.FindAsync(request, ct) is { } completed) return Replay(request, completed);
                throw;
            }
        }

        return await scope.ExecuteAsync(async token =>
        {
            var replay = await scope.ReserveAsync(request, token);
            var lockedActor = await access.CurrentAsync(ReadMode.ForUpdate, token);
            RequireAuthority(hint, lockedActor, command.Target);
            if (replay is not null) return Replay(request, replay);

            // Identity → Fleet → Cargo → Trips → Order → Documents.
            var vehicle = proposal is null ? null : await vehicles.GetAsync(hint.VehicleId, ReadMode.ForUpdate, token);
            var load = command.Target is OrderState.Cancelled or OrderState.Closed
                ? await cargo.GetAsync(hint.CargoId, ReadMode.ForUpdate, token) : null;
            var trip = command.Target == OrderState.Closed ? null : await trips.GetAsync(hint.TripId, ReadMode.ForUpdate, token);
            var order = await ReadRequiredAsync(command.Id, ReadMode.ForUpdate, token);
            RequireAuthority(order, lockedActor, command.Target);
            CheckVersion(order, checkVersion);
            if (proposal is not null && (order.Version != hint.Version || vehicle?.Version != proposal.VehicleVersion ||
                load?.Version != proposal.CargoVersion || trip?.Version != proposal.TripVersion))
                throw new ContractFailure(ErrorCodes.StaleVersion, order.Id);

            if (command.Target == OrderState.Delivered)
            {
                var document = await documents.GetAsync(command.EvidenceId!.Value, ReadMode.ForUpdate, token);
                if (document is not { Purpose: DocumentPurpose.DeliveryEvidence, State: DocumentState.Available } ||
                    document.SubjectId != order.Id || document.OwnerId != order.DriverId)
                    throw new ContractFailure(ErrorCodes.NotFound, command.EvidenceId);
            }
            var now = await scope.UtcNowAsync(token);
            var updated = Order.Move(order, command.Target, now, command.Reason, command.EvidenceId);
            switch (command.Target)
            {
                case OrderState.Cancelled:
                    RequireAssigned(load, order);
                    RequireTrip(trip, order, activeOnly: false);
                    if (proposal!.Change is { } change)
                        await plans.RemoveAssignmentAsync(change, token);
                    else
                        await initialTrips.CancelAsync(order.TripId, proposal.TripVersion, order.Id, token);
                    await assignments.CancelAssignmentAsync(order.CargoId, load!.Version, order.Id, token);
                    break;
                case OrderState.Loaded:
                case OrderState.Delivered:
                    RequireTrip(trip, order, activeOnly: true);
                    await stops.CompleteStopAsync(order.TripId, trip!.Version, order.Id, command.StopId!.Value,
                        command.Target == OrderState.Loaded ? StopKind.Pickup : StopKind.Delivery, now, token);
                    break;
                case OrderState.InTransit:
                    RequireTrip(trip, order, activeOnly: true);
                    break;
                case OrderState.Closed:
                    RequireAssigned(load, order);
                    await assignments.CompleteAsync(order.CargoId, load!.Version, order.Id, token);
                    break;
            }
            await SaveAsync(order, updated, actor.Id, token);
            var result = updated.Access();
            await scope.CompleteAsync(request, new(Order: result), token);
            return result;
        }, ct);
    }

    private async Task<CancellationPlan> PlanCancellationAsync(OrderRecord order, CancellationToken ct)
    {
        if (order.State != OrderState.Confirmed) throw new ContractFailure(ErrorCodes.StateConflict, order.Id);
        var vehicle = await vehicles.GetAsync(order.VehicleId, ReadMode.Snapshot, ct);
        var load = await cargo.GetAsync(order.CargoId, ReadMode.Snapshot, ct);
        var trip = await trips.GetAsync(order.TripId, ReadMode.Snapshot, ct);
        RequireAssigned(load, order);
        RequireTrip(trip, order, activeOnly: false);
        if (vehicle is not { Active: true } || vehicle.DriverId != order.DriverId)
            throw new ContractFailure(ErrorCodes.StateConflict, order.Id);
        if (trip!.PrimaryOrderId == order.Id && trip.Commitments.Length == 1)
            return new(trip.Version, vehicle.Version, load!.Version, null);
        var result = await replanner.WithoutOrderAsync(trip, vehicle, order.Id, ct);
        return new(trip.Version, vehicle.Version, load!.Version,
            new(order.TripId, trip.Version, order.Id, order.CargoId, vehicle.Version,
                result.Route, result.Packing, result.PlanHash));
    }

    public async Task SetOpenDisputeAsync(Guid orderId, long expectedVersion, bool isOpen, CancellationToken ct)
    {
        // ForUpdate requires the caller's transaction, so the dispute and flag commit together.
        var order = await ReadRequiredAsync(orderId, ReadMode.ForUpdate, ct);
        var updated = Order.SetDispute(order, expectedVersion, isOpen, await scope.UtcNowAsync(ct));
        await store.SaveOrderAsync(updated, order.Version, access.ActorId,
            isOpen ? "DisputeOpened" : "DisputeResolved", ct);
    }

    public async Task<int> SweepAsync(CancellationToken ct)
    {
        int closed = 0;
        foreach (var id in await store.DueOrdersAsync(settings.BatchSize, ct))
        {
            var hint = await store.ReadOrderAsync(id, ReadMode.Snapshot, ct);
            if (hint is null) continue;
            if (await scope.ExecuteAsync(async token =>
            {
                var load = await cargo.GetAsync(hint.CargoId, ReadMode.ForUpdate, token);
                var order = await ReadRequiredAsync(id, ReadMode.ForUpdate, token);
                var now = await scope.UtcNowAsync(token);
                if (order.State != OrderState.Delivered || order.HasOpenDispute ||
                    order.DeliveredAt is not { } delivered || now < delivered.AddHours(72)) return false;
                RequireAssigned(load, order);
                await assignments.CompleteAsync(order.CargoId, load!.Version, order.Id, token);
                await SaveAsync(order, Order.Move(order, OrderState.Closed, now, reason: "AutoClosed", automatic: true), null, token);
                return true;
            }, ct)) closed++;
        }
        return closed;
    }

    private async Task SaveAsync(OrderRecord previous, OrderRecord current, Guid? actor, CancellationToken ct)
    {
        await store.SaveOrderAsync(current, previous.Version, actor, null, ct);
        await events.OrderAsync(current, ct);
    }

    private async Task<OrderRecord> ReadRequiredAsync(Guid id, ReadMode mode, CancellationToken ct) =>
        await store.ReadOrderAsync(id, mode, ct) ?? throw new ContractFailure(ErrorCodes.NotFound, id);

    private static void RequireAuthority(OrderRecord order, ActorSnapshot actor, OrderState target)
    {
        bool driver = OrderAccess.IsDriver(order, actor);
        bool shipper = OrderAccess.IsShipper(order, actor);
        if (!driver && !shipper) throw new ContractFailure(ErrorCodes.NotFound, order.Id);
        if (target == OrderState.Closed ? !shipper : target != OrderState.Cancelled && !driver)
            throw new ContractFailure(ErrorCodes.Forbidden, order.Id);
    }

    private static void RequireAssigned(CargoSnapshot? load, OrderRecord order)
    {
        if (load is not { State: CargoState.Assigned } || load.ShipperId != order.ShipperId)
            throw new ContractFailure(ErrorCodes.StateConflict, order.Id);
    }

    private static void RequireTrip(TripSnapshot? trip, OrderRecord order, bool activeOnly)
    {
        if (trip is null || trip.DriverId != order.DriverId || trip.VehicleId != order.VehicleId ||
            (trip.State != TripState.Active && (activeOnly || trip.State != TripState.Planned)))
            throw new ContractFailure(ErrorCodes.StateConflict, order.Id);
    }

    private static void CheckVersion(OrderRecord order, Func<long, Error?> check)
    {
        if (check(order.Version) is { } error) throw new ContractFailure(error.Code, order.Id);
    }

    private static OrderAccessSnapshot Replay(OrdersRequest key, OrdersReplay replay) =>
        replay.Hash == key.Hash && replay.Response?.Order is { } order
            ? order : throw new ContractFailure(ErrorCodes.StateConflict);
}
