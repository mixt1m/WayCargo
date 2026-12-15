using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Application;

public sealed class TripReplanner(ITripStore store, TripPlanner planner,
    IEnumerable<ILoadFeasibilityStrategy> solvers, IEnumerable<ILoadPlanVerifier> verifiers,
    ITripFingerprint fingerprint, ITripsCommandScope scope) : ITripReplanner
{
    public async Task<RemainingPlan> WithoutOrderAsync(TripSnapshot trip, VehicleSpecSnapshot vehicle,
        Guid orderId, CancellationToken ct)
    {
        var current = await store.GetAsync(trip.Id, ReadMode.Snapshot, ct) ??
            throw new ContractFailure(ErrorCodes.NotFound, trip.Id);
        if (current.Version != trip.Version || current.VehicleVersion != vehicle.Version)
        {
            throw new ContractFailure(ErrorCodes.StaleVersion, trip.Id);
        }

        var removed = current.Commitments.SingleOrDefault(item => item.OrderId == orderId);
        current.Require(removed is not null && vehicle.Id == current.VehicleId && vehicle.Active &&
            current.Plan!.Stops.Where(item => item.Stop.OrderId == orderId)
                .All(item => item.Stop.State == StopState.Pending) &&
            !current.Onboard.Any(placement => removed!.Cargo.Pieces.Any(piece => piece.Id == placement.PieceId)));

        var solver = solvers.SingleOrDefault() ?? throw new ContractFailure(ErrorCodes.ProviderUnavailable);
        var verifier = verifiers.SingleOrDefault() ?? throw new ContractFailure(ErrorCodes.ProviderUnavailable);
        var commitments = current.Commitments.Remove(removed!);
        var stops = current.RestoreOriginalFinish(current.Plan!.Stops.Where(item => item.Stop.OrderId != orderId)
            .Select(item => item.Stop).ToImmutableArray());
        bool extendedTrip = current.HasMovedFinish || current.HasOriginalFinishStop;
        RoutePlanSnapshot route;
        if (current.State == TripState.Active && extendedTrip)
        {
            var now = await scope.UtcNowAsync(ct);
            var prefix = TripPlanEdit.ProtectedPrefix(current, current, now);
            route = await planner.EditActiveAsync(current, vehicle, stops, prefix, now, ct);
        }
        else
        {
            route = await planner.BuildAsync(current, vehicle, stops, ct);
        }
        if (extendedTrip && route.Route.Territory == Territory.ForeignDetected)
            throw new ContractFailure(ErrorCodes.NoRoute, trip.Id);
        route = route with { Capacity = TripPlanner.Capacity(route, vehicle, commitments) };

        var cargoById = commitments.ToDictionary(item => item.Cargo.Id, item => item.Cargo);
        var moves = stops.Where(stop => stop.State == StopState.Pending && stop.CargoId.HasValue)
            .SelectMany(stop => LoadingOrder.AtStop(stop.Id, stop.CargoId!.Value,
                stop.Kind == StopKind.Pickup ? LoadOperation.Pickup : LoadOperation.Delivery,
                cargoById[stop.CargoId.Value].Pieces))
            .ToImmutableArray();
        var relevantPieces = moves.Select(move => move.PieceId)
            .Concat(current.Onboard.Select(placement => placement.PieceId)).ToHashSet();
        var input = new PackingInput(vehicle,
            [.. commitments.SelectMany(item => item.Cargo.Pieces).Where(piece => relevantPieces.Contains(piece.Id))],
            current.Onboard, moves);
        var solved = solver.Solve(input, 100_000, ct);
        if (solved.Status != PackingStatus.Feasible || solved.Plan is not { } packing)
        {
            throw new ContractFailure(solved.Status switch
            {
                PackingStatus.ProvenInfeasible => ErrorCodes.ProvenInfeasible,
                PackingStatus.NotFoundWithinBudget => ErrorCodes.NotFoundWithinBudget,
                _ => ErrorCodes.NeedsManualReview
            });
        }

        if (!verifier.Verify(input, packing, ct).Passed)
        {
            throw new ContractFailure(ErrorCodes.NeedsManualReview);
        }

        var hash = fingerprint.Sha256(PlanHashInput.Create(new Inputs(removed!.Cargo.Version, trip.Version,
            vehicle.Version, route.Route.ProviderRevision, packing.AlgorithmVersion), route, packing, []));
        return new(route, packing, hash);
    }
}
