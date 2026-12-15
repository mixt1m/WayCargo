using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Application;

public sealed class TripPorts(ITripStore store, IVehicleReadService vehicles, TripEvents events, ITripsCommandScope scope,
    ITripFingerprint fingerprint)
    : ITripSnapshotReader, ITripPlanPort, ITripOrderLifecyclePort, IInitialTripPort
{
    public async Task<TripSnapshot?> GetAsync(Guid tripId, ReadMode mode, CancellationToken ct)
    {
        var trip = await store.GetAsync(tripId, mode, ct);
        if (trip is null) return null;
        var vehicle = await vehicles.GetAsync(trip.VehicleId, ReadMode.Snapshot, ct);
        if (vehicle is null || vehicle.Version != trip.VehicleVersion)
            throw new ContractFailure(ErrorCodes.StaleVersion, trip.VehicleId);
        return trip.Snapshot();
    }

    public Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct) =>
        store.HasCommitmentsAsync(vehicleId, ct);

    public Task ApplyAssignmentAsync(TripChange change, CargoSnapshot assignedCargo, CancellationToken ct) =>
        ChangeAsync(change, assignedCargo, ct);

    public Task RemoveAssignmentAsync(TripChange change, CancellationToken ct) => ChangeAsync(change, null, ct);

    public async Task CreateAsync(InitialTripAssignment assignment, CargoSnapshot cargo, CancellationToken ct)
    {
        var vehicle = await vehicles.GetAsync(assignment.VehicleId, ReadMode.Snapshot, ct);
        if (vehicle is not { Active: true } || vehicle.DriverId != assignment.DriverId ||
            vehicle.Version != assignment.VehicleVersion)
            throw new ContractFailure(ErrorCodes.StaleVersion, assignment.VehicleId);
        var trip = Trip.CreateInitial(assignment, cargo, TripPlanner.Profile(vehicle));
        trip.Require(assignment.Route.Capacity.SequenceEqual(TripPlanner.Capacity(assignment.Route, vehicle, trip.Commitments)));
        await store.SaveAsync(trip, null, ct);
        await events.AppendAsync(trip, TripsEventTypes.Planned, ct);
    }

    public async Task CancelAsync(Guid tripId, long expectedVersion, Guid orderId, CancellationToken ct)
    {
        var current = await LockAsync(tripId, expectedVersion, ct);
        var cancelled = current.CancelInitial(orderId);
        await store.SaveAsync(cancelled, expectedVersion, ct);
        await events.AppendAsync(cancelled, TripsEventTypes.Cancelled, ct);
    }

    public async Task CompleteStopAsync(Guid tripId, long expectedVersion, Guid orderId, Guid stopId,
        StopKind kind, DateTimeOffset occurredAt, CancellationToken ct)
    {
        var current = await LockAsync(tripId, expectedVersion, ct);
        current.Require(orderId != Guid.Empty && occurredAt <= await scope.UtcNowAsync(ct));
        var updated = current.Complete(stopId, orderId, kind, occurredAt);
        await SaveAsync(current, updated, ct);
    }

    private async Task ChangeAsync(TripChange change, CargoSnapshot? cargo, CancellationToken ct)
    {
        // Orders already holds Fleet before acquiring Trips. Read the bound transaction
        // without acquiring a new lock in reverse order.
        var trip = await LockAsync(change.TripId, change.ExpectedVersion, ct);
        var vehicle = await vehicles.GetAsync(trip.VehicleId, ReadMode.Snapshot, ct);
        if (vehicle is null || vehicle.Version != change.VehicleVersion || trip.VehicleVersion != vehicle.Version)
        {
            throw new ContractFailure(ErrorCodes.StaleVersion, trip.VehicleId);
        }

        trip.Require(vehicle.Active && vehicle.DriverId == trip.DriverId && trip.State is TripState.Planned or TripState.Active);
        var old = trip.Plan!;
        var proposal = change.NextRoute;
        trip.Require(change.OrderId != Guid.Empty && proposal.Version == TripPlanner.NextPlanVersion(old) &&
            proposal.Stops.Length is >= 2 and <= 50 && proposal.Stops.Select(item => item.Stop.Id).Distinct().Count() ==
                proposal.Stops.Length && proposal.Stops.All(item => item.Stop.Id != Guid.Empty));
        var selected = trip.Commitments.SingleOrDefault(item => item.OrderId == change.OrderId);
        var oldIds = old.Stops.Select(item => item.Stop.Id).ToHashSet();
        var original = trip.OriginalFinishStop;
        var added = proposal.Stops.Where(item => !oldIds.Contains(item.Stop.Id)).ToImmutableArray();
        var inserted = added.Where(item => item.Stop.Id != original?.Id).ToImmutableArray();
        var originalAdded = added.SingleOrDefault(item => item.Stop.Id == original?.Id);
        var commitments = trip.Commitments;
        var previousEnd = old.Stops[^1].Stop;
        var nextEnd = proposal.Stops[^1].Stop;
        bool movedFinish = previousEnd != nextEnd;
        trip.Require(trip.Snapshot().PreservesOriginalFinish(proposal));
        if (originalAdded is not null)
        {
            var oldTail = old.Stops.Last(item => item.Stop.Id != previousEnd.Id &&
                (cargo is not null || item.Stop.OrderId != change.OrderId));
            trip.Require((movedFinish || trip.HasMovedFinish) &&
                proposal.Stops.Take(proposal.Stops.IndexOf(originalAdded)).Any(item => item.Stop.Id == oldTail.Stop.Id) &&
                originalAdded.Departure == TravelTime.SlotEnd(
                    originalAdded.Arrival > original!.Visit.Window.Start ? originalAdded.Arrival : original.Visit.Window.Start,
                    original.Visit.ServiceSeconds, trip.Input.Unavailable));
        }
        if (movedFinish)
        {
            var finish = trip.GetFlexibleFinish();
            var delivery = proposal.Stops[^2].Stop;
            trip.Require(cargo is not null && finish is not null && finish.Allows(previousEnd, delivery, original is not null) &&
                nextEnd == finish.AfterDelivery(previousEnd, delivery, original is null ? null : trip.Input.LatestEnd) &&
                proposal.Route.Legs.Length == proposal.Stops.Length - 1 &&
                proposal.Route.Legs[^1] == new Leg(0, 0) &&
                proposal.Stops[^1].Arrival == proposal.Stops[^2].Departure);
        }
        long cargoVersion;
        if (cargo is not null)
        {
            trip.Require(selected is null && cargo.Id == change.CargoId && cargo.State == CargoState.Published &&
                !commitments.Any(item => item.Cargo.Id == cargo.Id) && inserted.Length == 2 &&
                inserted[0].Stop.Kind == StopKind.Pickup && inserted[1].Stop.Kind == StopKind.Delivery &&
                inserted.All(item => item.Stop.CargoId == cargo.Id && item.Stop.OrderId is null &&
                    item.Stop.State == StopState.Pending && item.Stop.ActualAt is null) &&
                inserted[0].Stop.Visit == cargo.Pickup && inserted[1].Stop.Visit == cargo.Delivery &&
                proposal.Route.Territory != Territory.ForeignDetected);
            var baseline = old.Stops;
            var frozenAt = (trip.Base?.At ?? trip.Input.Departure).AddSeconds(trip.Input.FrozenHorizonSeconds);
            int protectedCount = baseline.TakeWhile(item => item.Stop.State == StopState.Completed ||
                item.Arrival <= frozenAt).Count();
            trip.Require(protectedCount <= proposal.Stops.Length &&
                proposal.Stops.Take(protectedCount).SequenceEqual(baseline.Take(protectedCount)));
            commitments = commitments.Add(new(change.OrderId, cargo));
            cargoVersion = cargo.Version;
        }
        else
        {
            trip.Require(selected is not null && selected.Cargo.Id == change.CargoId && inserted.IsEmpty &&
                old.Stops.Where(item => item.Stop.OrderId == change.OrderId)
                    .All(item => item.Stop.State == StopState.Pending) &&
                !trip.Onboard.Any(placement => selected!.Cargo.Pieces.Any(piece => piece.Id == placement.PieceId)));
            commitments = commitments.Remove(selected!);
            cargoVersion = selected!.Cargo.Version;
        }

        if (trip.State == TripState.Active && (movedFinish || trip.HasOriginalFinishStop ||
            trip.HasMovedFinish && (original is not null || cargo is null)))
        {
            var now = await scope.UtcNowAsync(ct);
            if (trip.Base is { } operationalBase && operationalBase.At > now) now = operationalBase.At;
            var count = TripPlanEdit.ProtectedPrefix(trip, trip, now);
            trip.Require(proposal.Stops.Take(count).SequenceEqual(old.Stops.Take(count)));
            if (movedFinish)
                trip.Require(inserted[0].Arrival > now.AddSeconds(trip.Input.FrozenHorizonSeconds));
            var legs = Math.Max(0, count - 1);
            trip.Require(proposal.Route.Legs.Take(legs).SequenceEqual(old.Route.Legs.Take(legs)) &&
                proposal.Route.Lines.Take(legs).Zip(old.Route.Lines.Take(legs)).All(pair => pair.First.SequenceEqual(pair.Second)));
        }
        var expected = old.Stops.Where(item => cargo is not null || item.Stop.OrderId != change.OrderId)
            .Select(item => item.Stop.Id == previousEnd.Id ? nextEnd : item.Stop);
        trip.Require(proposal.Stops.Where(item => oldIds.Contains(item.Stop.Id)).Select(item => item.Stop)
            .SequenceEqual(expected) && proposal.Stops[0].Stop.Kind == StopKind.Start &&
            proposal.Stops[^1].Stop.Kind == StopKind.End &&
            proposal.Route.Legs.Length == proposal.Stops.Length - 1 &&
            proposal.Route.Lines.Length == proposal.Route.Legs.Length &&
            proposal.Stops.Where(item => item.Stop.State == StopState.Completed)
                .SequenceEqual(old.Stops.Where(item => item.Stop.State == StopState.Completed)) &&
            proposal.Stops.All(item => item.Stop.State == StopState.Completed ||
                item.Arrival <= item.Departure && item.Departure <= trip.Input.LatestEnd &&
                item.Departure <= item.Stop.Visit.Window.End) &&
            proposal.Stops.Zip(proposal.Stops.Skip(1)).All(pair => (pair.First.Stop.ActualAt ?? pair.First.Departure) <=
                (pair.Second.Stop.ActualAt ?? pair.Second.Arrival)) &&
            proposal.Capacity.SequenceEqual(TripPlanner.Capacity(proposal, vehicle, commitments)));

        var ids = inserted.Select(item => item.Stop.Id).ToImmutableArray();
        var hash = fingerprint.Sha256(PlanHashInput.Create(new Inputs(cargoVersion, trip.Version, vehicle.Version,
            proposal.Route.ProviderRevision, change.NextPacking.AlgorithmVersion), proposal, change.NextPacking, ids));
        trip.Require(string.Equals(hash, change.PlanHash, StringComparison.Ordinal));
        var idSet = ids.ToHashSet();
        var anchored = proposal with
        {
            Stops = [.. proposal.Stops.Select(item => idSet.Contains(item.Stop.Id)
                ? item with { Stop = item.Stop with { OrderId = change.OrderId } } : item)]
        };
        var updated = trip.Next() with
        {
            Plan = anchored, Packing = change.NextPacking, Commitments = commitments
        };
        await SaveAsync(trip, updated, ct);
    }

    private async Task<Trip> LockAsync(Guid id, long version, CancellationToken ct)
    {
        var trip = await store.GetAsync(id, ReadMode.ForUpdate, ct) ?? throw new ContractFailure(ErrorCodes.NotFound, id);
        return trip.Version == version ? trip : throw new ContractFailure(ErrorCodes.StaleVersion, id);
    }

    private async Task SaveAsync(Trip current, Trip updated, CancellationToken ct)
    {
        await store.SaveAsync(updated, current.Version, ct);
        await events.AppendAsync(updated, TripsEventTypes.PlanChanged, ct);
    }
}
