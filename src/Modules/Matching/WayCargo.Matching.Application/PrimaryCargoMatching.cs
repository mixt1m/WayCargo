using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Application;

public sealed record StoredPrimaryCargo(string RequestHash, PrimaryCargoCalculation Calculation);

public interface IPrimaryCargoStore
{
    Task<StoredPrimaryCargo?> GetByIdAsync(Guid driver, Guid id, CancellationToken ct);
    Task<StoredPrimaryCargo?> GetByKeyAsync(Guid driver, string key, CancellationToken ct);
    Task<bool> TrySaveAsync(Guid driver, string key, StoredPrimaryCargo stored, CancellationToken ct);
}

public sealed class PrimaryCargoMatching(MatchingAccess access, ICargoReadService cargos, IVehicleReadService vehicles,
    ITripAvailabilityReader availability, IInitialTripPlanner planner, ILoadFeasibilityStrategy solver,
    ILoadPlanVerifier verifier, IMatchingFingerprint fingerprint, IPrimaryCargoStore store, PassBudget budget,
    SearchLimits limits, TimeProvider clock, ManualMatchingSlots slots)
    : IPrimaryCargoCalculationReader, IPrimaryCargoRevalidator
{
    public Task<PrimaryCargoCalculation> CalculateAsync(Guid driver, PrimaryCargoRequest request, string key,
        CancellationToken ct)
    {
        if (key.Length is < 1 or > 128 || key.Any(c => c is < '!' or > '~' or ','))
            throw new ContractFailure(ErrorCodes.BadRequest);

        request = Normalize(request);
        var hash = fingerprint.Sha256(request);
        return WithinBudgetAsync(async token =>
        {
            await access.DriverAsync(driver, token);
            if (await store.GetByKeyAsync(driver, key, token) is { } replay) return await ReplayAsync(replay, token);

            return await InSlotAsync(driver, async () =>
            {
                if (await store.GetByKeyAsync(driver, key, token) is { } completed)
                    return await ReplayAsync(completed, token);

                var inputs = await ReadInputsAsync(driver, request, null, token);
                var searchSettings = request.SearchSettings ?? new();
                var effectiveRequest = request with
                {
                    SearchSettings = searchSettings with
                    {
                        FinishMode = searchSettings.FinishMode ?? TripFinishMode.Flexible,
                        MaxFinishDistanceKm = searchSettings.MaxFinishDistanceKm ?? TripSearchSettings.DefaultFinishDistanceKm
                    }
                };
                var result = await BuildAsync(driver, Guid.CreateVersion7(), effectiveRequest, inputs, null, token);
                await ValidateAsync(driver, result, checkCalculationTtl: true, token);
                if (await store.TrySaveAsync(driver, key, new(hash, result), token)) return result;

                var winner = await store.GetByKeyAsync(driver, key, token)
                    ?? throw new ContractFailure(ErrorCodes.StateConflict);
                return await ReplayAsync(winner, token);
            });
        }, ct);

        async Task<PrimaryCargoCalculation> ReplayAsync(StoredPrimaryCargo stored, CancellationToken token)
        {
            if (!string.Equals(stored.RequestHash, hash, StringComparison.Ordinal))
                throw new ContractFailure(ErrorCodes.StateConflict);
            return await ValidateAsync(driver, stored.Calculation, checkCalculationTtl: true, token);
        }
    }

    public async Task<PrimaryCargoCalculation> GetCurrentAsync(Guid driverId, Guid calculationId, CancellationToken ct)
    {
        await access.DriverAsync(driverId, ct);
        var stored = await store.GetByIdAsync(driverId, calculationId, ct)
            ?? throw new ContractFailure(ErrorCodes.NotFound);
        return await ValidateAsync(driverId, stored.Calculation, checkCalculationTtl: true, ct);
    }

    public Task<PrimaryCargoCalculation> RecalculateAsync(PrimaryCargoCalculation submitted, CancellationToken ct)
    {
        var driver = submitted.Terms.DriverId;
        return WithinBudgetAsync(async token =>
        {
            await access.DriverAsync(driver, token);
            return await InSlotAsync(driver, async () =>
            {
                var inputs = await ReadInputsAsync(driver, submitted.Request, submitted.Inputs, token);
                var result = await BuildAsync(driver, submitted.Id, submitted.Request, inputs, submitted, token);
                return await ValidateAsync(driver, result, checkCalculationTtl: false, token);
            });
        }, ct);
    }

    private async Task<PrimaryCargoCalculation> BuildAsync(Guid driver, Guid id, PrimaryCargoRequest request,
        CurrentInputs current, PrimaryCargoCalculation? submitted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (cargo, vehicle, driverVersion, documents) = current;
        CargoFit.Check(cargo, vehicle);
        if (limits.MaxRoutingStops < (request.Origin.Location == cargo.Pickup.Place.Location ||
            cargo.Pickup.Place.Location == cargo.Delivery.Place.Location ? 2 : 3))
            throw new ContractFailure(ErrorCodes.NotFoundWithinBudget);

        Window interval = new(request.Departure, request.LatestEnd);
        Stop[] stops =
        [
            MakeStop(0, StopKind.Start, new(request.Origin, interval, 0), null),
            MakeStop(1, StopKind.Pickup, cargo.Pickup, cargo.Id),
            MakeStop(2, StopKind.Delivery, cargo.Delivery, cargo.Id),
            MakeStop(3, StopKind.End, new(cargo.Delivery.Place, interval, 0), null)
        ];
        var moves = LoadingOrder.AtStop(stops[1].Id, cargo.Id, LoadOperation.Pickup, cargo.Pieces)
            .Concat(LoadingOrder.AtStop(stops[2].Id, cargo.Id, LoadOperation.Delivery, cargo.Pieces));
        PackingInput packingInput = new(vehicle, cargo.Pieces, [], [.. moves]);
        var packed = solver.Solve(packingInput, limits.PackingExpansions, ct);
        if (packed.Status != PackingStatus.Feasible) throw new ContractFailure(packed.Status.ToString());
        if (packed.Plan is not { } packing || !verifier.Verify(packingInput, packing, ct).Passed)
            throw new ContractFailure(ErrorCodes.NeedsManualReview);

        var plan = await planner.BuildAsync(vehicle, cargo, [.. stops], interval, request.Unavailable, ct);
        var duration = plan.Metrics?.Time.TotalSeconds ?? (long)(plan.Stops[^1].Departure - request.Departure).TotalSeconds;
        var economics = TripEconomics.CalculateTotal(cargo.OfferPrice, request.Costs!, plan.Route, duration);
        var warnings = MatchingRouteWarnings.From(plan.Route);
        PrimaryCargoInputs inputs = new(cargo.Version, vehicle.Version, driverVersion, documents.DriverDocumentId,
            documents.DriverDocumentVersion, documents.VehicleDocumentId, documents.VehicleDocumentVersion,
            plan.Route.ProviderRevision, packing.AlgorithmVersion);
        PrimaryCargoTerms terms = new(cargo.Id, vehicle.Id, driver, cargo.ShipperId, cargo.OfferPrice,
            cargo.Pickup.Window, cargo.Delivery.Window, fingerprint.Sha256(new
            {
                Schema = "PrimaryCargoTerms.v1", DriverId = driver, cargo.ShipperId, Request = request,
                cargo.OfferPrice, cargo.Pickup, cargo.Delivery, VehicleVersion = vehicle.Version,
                PickupArrival = plan.Stops[1].Arrival, PickupDeparture = plan.Stops[1].Departure,
                DeliveryArrival = plan.Stops[2].Arrival, DeliveryDeparture = plan.Stops[2].Departure,
                Road = plan.Route.Total, Economics = economics with { Details = null }, Warnings = warnings
            }));
        var ttl = clock.GetUtcNow().AddSeconds(limits.RecommendationTtlSeconds);
        var validUntil = submitted?.ValidUntil ?? (ttl < cargo.ExpiresAt ? ttl : cargo.ExpiresAt);
        return new(id, validUntil, request, inputs, terms, plan, packing, economics,
            fingerprint.Sha256(PrimaryCargoPlanHashInput.Create(inputs, plan, packing)), warnings);

        Stop MakeStop(int index, StopKind kind, Visit visit, Guid? cargoId) =>
            new(submitted?.ProposedRoute.Stops[index].Stop.Id ?? Guid.CreateVersion7(),
                kind, StopState.Pending, cargoId, null, visit, null);
    }

    private async Task<PrimaryCargoCalculation> ValidateAsync(Guid driver, PrimaryCargoCalculation result,
        bool checkCalculationTtl, CancellationToken ct)
    {
        if (result.Terms.DriverId != driver) throw new ContractFailure(ErrorCodes.NotFound);
        if (checkCalculationTtl && result.ValidUntil <= clock.GetUtcNow()) throw new ContractFailure(ErrorCodes.Expired);
        await ReadInputsAsync(driver, result.Request, result.Inputs, ct);
        if (checkCalculationTtl && result.ValidUntil <= clock.GetUtcNow()) throw new ContractFailure(ErrorCodes.Expired);
        return result;
    }

    private async Task<CurrentInputs> ReadInputsAsync(Guid driver, PrimaryCargoRequest request, PrimaryCargoInputs? expected,
        CancellationToken ct)
    {
        var actor = await access.DriverSnapshotAsync(driver, ct);
        if (await vehicles.GetAsync(request.VehicleId, ReadMode.Snapshot, ct) is not { } vehicle ||
            vehicle.Id != request.VehicleId || vehicle.DriverId != driver)
            throw new ContractFailure(ErrorCodes.NotFound);
        if (!vehicle.Active) throw new ContractFailure(ErrorCodes.StateConflict);
        var documents = await access.EligibilityAsync(driver, vehicle.Id, ct);

        var cargo = await cargos.GetAsync(request.CargoId, ReadMode.Snapshot, ct);
        if (cargo is null || cargo.Id != request.CargoId || cargo.State == CargoState.Draft)
            throw new ContractFailure(ErrorCodes.NotFound);
        if (cargo.State == CargoState.Expired) throw new ContractFailure(ErrorCodes.Expired);
        if (cargo.State != CargoState.Published)
            throw new ContractFailure(expected is null ? ErrorCodes.StateConflict : ErrorCodes.StaleVersion);
        RequireTimeValid();
        if (expected is not null && (cargo.Version != expected.CargoVersion || vehicle.Version != expected.VehicleVersion ||
            actor.Version != expected.DriverVersion || documents.DriverDocumentId != expected.DriverDocumentId ||
            documents.DriverDocumentVersion != expected.DriverDocumentVersion ||
            documents.VehicleDocumentId != expected.VehicleDocumentId ||
            documents.VehicleDocumentVersion != expected.VehicleDocumentVersion))
            throw new ContractFailure(ErrorCodes.StaleVersion);

        var busy = await availability.GetAsync(driver, vehicle.Id, new(request.Departure, request.LatestEnd), ct);
        RequireTimeValid();
        if (busy.VehicleBusy) throw new ContractFailure(ErrorCodes.VehicleBusy);
        if (busy.DriverBusy) throw new ContractFailure(ErrorCodes.DriverBusy);
        ct.ThrowIfCancellationRequested();
        return new(cargo, vehicle, actor.Version, documents);

        void RequireTimeValid()
        {
            var now = clock.GetUtcNow();
            if (cargo.ExpiresAt <= now || request.Departure < now) throw new ContractFailure(ErrorCodes.Expired);
        }
    }

    private async Task<PrimaryCargoCalculation> WithinBudgetAsync(
        Func<CancellationToken, Task<PrimaryCargoCalculation>> action, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(budget.DeadlineSeconds));
        try { return await action(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ContractFailure(ErrorCodes.NotFoundWithinBudget);
        }
    }

    private async Task<PrimaryCargoCalculation> InSlotAsync(Guid driver, Func<Task<PrimaryCargoCalculation>> action)
    {
        if (!slots.TryEnter(driver)) throw new ContractFailure(ErrorCodes.QuotaExceeded);
        try { return await action(); }
        finally { slots.Exit(driver); }
    }

    private static PrimaryCargoRequest Normalize(PrimaryCargoRequest request)
    {
        request.SearchSettings?.Validate();
        var unavailable = request.Unavailable.IsDefault ? [] : request.Unavailable;
        if (request.CargoId == Guid.Empty || request.VehicleId == Guid.Empty ||
            request.Origin is not { Location: not null, DisplayAddress.Length: > 0 and <= 500, TimeZoneId.Length: > 0 and <= 100 } ||
            string.IsNullOrWhiteSpace(request.Origin.DisplayAddress) ||
            (request.Origin.TimeZoneId != "UTC" && !TimeZoneInfo.TryConvertIanaIdToWindowsId(request.Origin.TimeZoneId, out _)) ||
            !ValidWindow(new(request.Departure, request.LatestEnd)) ||
            request.LatestEnd - request.Departure > TimeSpan.FromDays(365) ||
            unavailable.Length > 100 || unavailable.Any(window => window is null || !ValidWindow(window)))
            throw new ContractFailure(ErrorCodes.InvalidInput);
        unavailable = [.. unavailable.OrderBy(window => window.Start)];
        if (unavailable.Zip(unavailable.Skip(1)).Any(pair => pair.First.End > pair.Second.Start))
            throw new ContractFailure(ErrorCodes.InvalidInput);
        var costs = request.Costs ?? new(null, null, null, null, null);
        TripEconomics.Validate(costs);
        return request with { Costs = costs, Unavailable = unavailable };

        static bool ValidWindow(Window window) => window.Start.Offset == TimeSpan.Zero &&
            window.End.Offset == TimeSpan.Zero && window.Start < window.End;
    }

    private sealed record CurrentInputs(CargoSnapshot Cargo, VehicleSpecSnapshot Vehicle, long DriverVersion,
        DocumentEligibility Documents);
}
