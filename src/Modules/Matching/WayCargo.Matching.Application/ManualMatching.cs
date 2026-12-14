using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Application;

public sealed record StoredManualRecommendation(RecommendationSnapshot Snapshot, ActiveRouteComparison? ActiveRoutes);

public interface IManualRecommendationStore
{
    Task<StoredManualRecommendation?> GetByIdAsync(Guid driver, Guid id, CancellationToken ct);
    Task<StoredManualRecommendation?> GetByKeyAsync(Guid driver, string key, CancellationToken ct);
    Task<bool> TrySaveAsync(Guid driver, string key, StoredManualRecommendation stored, CancellationToken ct);
}

// Each API instance admits two calculations and at most one per driver, with no waiting queue.
public sealed class ManualMatchingSlots
{
    private readonly HashSet<Guid> drivers = [];

    public bool TryEnter(Guid driver)
    {
        lock (drivers) return drivers.Count < 2 && drivers.Add(driver);
    }

    public void Exit(Guid driver)
    {
        lock (drivers) drivers.Remove(driver);
    }
}

public sealed class ManualMatching(MatchingAccess access, ICargoReadService cargos, InsertionSearch search,
    IManualRecommendationStore store, PassBudget budget, TimeProvider clock, ManualMatchingSlots slots)
{
    public async Task<Guid> CalculateAsync(Guid driver, Guid tripId, Guid cargoId, string key, CancellationToken ct)
    {
        if (tripId == Guid.Empty || cargoId == Guid.Empty ||
            key.Length is < 1 or > 128 || key.Any(c => c is < '!' or > '~' or ','))
            throw new ContractFailure(ErrorCodes.BadRequest);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(budget.DeadlineSeconds));
        var token = deadline.Token;
        try
        {
            await access.DriverAsync(driver, token);
            if (await store.GetByKeyAsync(driver, key, token) is { } replay) return await ReplayAsync(replay);
            if (!slots.TryEnter(driver)) throw new ContractFailure(ErrorCodes.QuotaExceeded);
            try
            {
                if (await store.GetByKeyAsync(driver, key, token) is { } completed) return await ReplayAsync(completed);
                var (trip, vehicle) = await access.InputsAsync(driver, tripId, token);
                var cargo = await PublishedAsync(cargoId, token);
                StoredManualRecommendation stored;
                try
                {
                    var pair = await search.ComputeWithComparisonAsync(null, Guid.CreateVersion7(),
                        Guid.CreateVersion7(), Guid.CreateVersion7(), cargo, trip, vehicle, token);
                    stored = new(pair.Snapshot, pair.ActiveRoutes);
                }
                catch (ContractFailure e) when (e.Code is ErrorCodes.NoRoute or ErrorCodes.ProvenInfeasible or
                    ErrorCodes.NeedsManualReview or ErrorCodes.UnsupportedProfile)
                {
                    await ValidateInputsAsync(driver, (cargo.Id, cargo.Version), (trip.Id, trip.Version),
                        (vehicle.Id, vehicle.Version), token);
                    throw;
                }
                await ValidateAsync(driver, stored.Snapshot, token);
                if (await store.TrySaveAsync(driver, key, stored, token)) return stored.Snapshot.Id;

                // Another API instance can finish the same command first.
                replay = await store.GetByKeyAsync(driver, key, token)
                    ?? throw new ContractFailure(ErrorCodes.StateConflict);
                return await ReplayAsync(replay);
            }
            finally { slots.Exit(driver); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ContractFailure(ErrorCodes.NotFoundWithinBudget);
        }

        async Task<Guid> ReplayAsync(StoredManualRecommendation replay)
        {
            if (replay.Snapshot.Terms.TripId != tripId || replay.Snapshot.Terms.CargoId != cargoId)
                throw new ContractFailure(ErrorCodes.StateConflict);
            await ValidateAsync(driver, replay.Snapshot, token);
            return replay.Snapshot.Id;
        }
    }

    public async Task<(RecommendationSnapshot Snapshot, TripSnapshot Trip, ActiveRouteComparison? ActiveRoutes)>
        GetCurrentAsync(Guid driver, Guid id, CancellationToken ct)
    {
        await access.DriverAsync(driver, ct);
        var stored = await store.GetByIdAsync(driver, id, ct) ?? throw new ContractFailure(ErrorCodes.NotFound);
        var trip = await ValidateAsync(driver, stored.Snapshot, ct);
        return (stored.Snapshot, trip, stored.ActiveRoutes);
    }

    private async Task<CargoSnapshot> PublishedAsync(Guid id, CancellationToken ct)
    {
        var cargo = await cargos.GetAsync(id, ReadMode.Snapshot, ct);
        if (cargo is { State: CargoState.Expired } && cargo.Id == id)
            throw new ContractFailure(ErrorCodes.Expired);
        if (cargo is not { State: CargoState.Published } || cargo.Id != id)
            throw new ContractFailure(ErrorCodes.NotFound);
        if (cargo.ExpiresAt <= clock.GetUtcNow()) throw new ContractFailure(ErrorCodes.Expired);
        return cargo;
    }

    private async Task<TripSnapshot> ValidateAsync(Guid driver, RecommendationSnapshot result, CancellationToken ct)
    {
        if (result.ValidUntil <= clock.GetUtcNow()) throw new ContractFailure(ErrorCodes.Expired);
        var (terms, inputs) = (result.Terms, result.Inputs);
        var trip = await ValidateInputsAsync(driver, (terms.CargoId, inputs.CargoVersion),
            (terms.TripId, inputs.TripVersion), (terms.VehicleId, inputs.VehicleVersion), ct);
        if (!trip.PreservesOriginalFinish(result.ProposedRoute))
            throw new ContractFailure(ErrorCodes.StaleVersion);
        if (result.ValidUntil <= clock.GetUtcNow()) throw new ContractFailure(ErrorCodes.Expired);
        return trip;
    }

    private async Task<TripSnapshot> ValidateInputsAsync(Guid driver, (Guid Id, long Version) cargo,
        (Guid Id, long Version) trip, (Guid Id, long Version) vehicle, CancellationToken ct)
    {
        try
        {
            var load = await PublishedAsync(cargo.Id, ct);
            var current = await access.InputsAsync(driver, trip.Id, ct);
            if (load.Version != cargo.Version || current.Trip.Version != trip.Version ||
                current.Vehicle.Id != vehicle.Id || current.Vehicle.Version != vehicle.Version)
                throw new ContractFailure(ErrorCodes.StaleVersion);
            return current.Trip;
        }
        catch (ContractFailure e) when (e.Code is ErrorCodes.NotFound or ErrorCodes.StateConflict)
        {
            throw new ContractFailure(ErrorCodes.StaleVersion);
        }
    }
}
