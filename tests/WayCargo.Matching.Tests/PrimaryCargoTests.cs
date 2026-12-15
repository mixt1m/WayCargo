using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Packing.Application;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Tests;

public sealed class PrimaryCargoTests
{
    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(501, 0, 0, 0)]
    [InlineData(25, 10_000_001, 0, 0)]
    [InlineData(25, 0, 604_801, 0)]
    [InlineData(25, 0, 0, -1)]
    public async Task RejectsInvalidTripSettingsBeforePlanning(int radius, long meters, long seconds, long frozen)
    {
        var fixture = new Fixture();
        var request = fixture.Request with { SearchSettings = new(radius, meters, seconds, frozen) };
        var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            fixture.Service().CalculateAsync(Fixture.Driver, request, "invalid-settings", default));
        Assert.Equal(ErrorCodes.InvalidInput, failure.Code);
        Assert.Equal(0, fixture.PlannerCalls);
    }

    [Fact]
    public async Task TripSettingsSurviveReplayAndPendingRecalculation()
    {
        var fixture = new Fixture();
        var service = fixture.Service();
        var settings = new TripSearchSettings(500, 90_000, 900, 0, TripFinishMode.Fixed, 34);
        var request = fixture.Request with { SearchSettings = settings };
        var result = await service.CalculateAsync(Fixture.Driver, request, "settings", default);
        Assert.Equal(settings, result.Request.SearchSettings);
        Assert.Equal(result, await service.CalculateAsync(Fixture.Driver, request, "settings", default));
        var recalculated = await service.RecalculateAsync(result, default);
        Assert.Equal(settings, recalculated.Request.SearchSettings);
        Assert.Equal(result.Terms.TermsHash, recalculated.Terms.TermsHash);
        var changed = await Assert.ThrowsAsync<ContractFailure>(() =>
            service.CalculateAsync(Fixture.Driver, fixture.Request, "settings", default));
        Assert.Equal(ErrorCodes.StateConflict, changed.Code);
    }

    [Fact]
    public async Task DefaultsToFlexibleOnlyForNewCalculationsAndPreservesLegacyTerms()
    {
        var fixture = new Fixture();
        var service = fixture.Service();
        var current = await service.CalculateAsync(Fixture.Driver, fixture.Request, "new", default);
        Assert.Equal(TripFinishMode.Flexible, current.Request.SearchSettings!.FinishMode);
        Assert.Equal(50, current.Request.SearchSettings.MaxFinishDistanceKm);
        var legacyRequest = current.Request with { SearchSettings = new() };
        var legacy = await service.RecalculateAsync(current with { Request = legacyRequest }, default);
        var restored = System.Text.Json.JsonSerializer.Deserialize<PrimaryCargoCalculation>(
            System.Text.Json.JsonSerializer.Serialize(legacy, WayCargo.BuildingBlocks.Infrastructure.WireJson.Options),
            WayCargo.BuildingBlocks.Infrastructure.WireJson.Options)!;
        Assert.Null(restored.Request.SearchSettings!.FinishMode);
        Assert.Equal(legacy.Terms.TermsHash, (await service.RecalculateAsync(restored, default)).Terms.TermsHash);
    }

    [Theory]
    [InlineData("Heavy", ErrorCodes.ProvenInfeasible)]
    [InlineData("Oversize", ErrorCodes.ProvenInfeasible)]
    [InlineData("Incompatible", ErrorCodes.ProvenInfeasible)]
    [InlineData("Unknown", ErrorCodes.NeedsManualReview)]
    [InlineData("Assigned", ErrorCodes.StateConflict)]
    [InlineData("Draft", ErrorCodes.NotFound)]
    [InlineData("Expired", ErrorCodes.Expired)]
    [InlineData("Inactive", ErrorCodes.StateConflict)]
    [InlineData("Outsider", ErrorCodes.NotFound)]
    [InlineData("Disabled", ErrorCodes.Forbidden)]
    [InlineData("DriverBusy", ErrorCodes.DriverBusy)]
    [InlineData("VehicleBusy", ErrorCodes.VehicleBusy)]
    public async Task RejectsInputsBeforeCallingThePlanner(string scenario, string code)
    {
        var fixture = new Fixture();
        switch (scenario)
        {
            case "Heavy": fixture.Cargo = fixture.Cargo with { TotalMassKg = 200 }; break;
            case "Oversize": fixture.ChangePiece(fixture.Cargo.Pieces[0] with { Size = new(4500, 1000, 1000) }); break;
            case "Incompatible":
                fixture.Vehicle = fixture.Vehicle with { Tags = ["Food"] };
                fixture.ChangePiece(fixture.Cargo.Pieces[0] with { IncompatibleTags = ["Food"] });
                break;
            case "Unknown": fixture.ChangePiece(fixture.Cargo.Pieces[0] with { ConstraintsKnown = false }); break;
            case "Assigned": fixture.Cargo = fixture.Cargo with { State = CargoState.Assigned }; break;
            case "Draft": fixture.Cargo = fixture.Cargo with { State = CargoState.Draft }; break;
            case "Expired": fixture.Cargo = fixture.Cargo with { ExpiresAt = fixture.GetUtcNow() }; break;
            case "Inactive": fixture.Vehicle = fixture.Vehicle with { Active = false }; break;
            case "Outsider": fixture.Vehicle = fixture.Vehicle with { DriverId = SearchTests.Id(89) }; break;
            case "Disabled": fixture.Enabled = false; break;
            case "DriverBusy": fixture.Busy = new(false, true); break;
            case "VehicleBusy": fixture.Busy = new(true, true); break;
        }

        var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            fixture.Service().CalculateAsync(Fixture.Driver, fixture.Request, "key", default));
        Assert.Equal(code, failure.Code);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Null(fixture.Stored);
    }

    [Theory]
    [InlineData("cargo")]
    [InlineData("vehicle")]
    [InlineData("actor")]
    [InlineData("document")]
    public async Task DetectsVersionChangesBeforeSavingAndAtRead(string input)
    {
        var fixture = new Fixture();
        var service = fixture.Service();
        void Change()
        {
            switch (input)
            {
                case "cargo": fixture.Cargo = fixture.Cargo with { Version = 2 }; break;
                case "vehicle": fixture.Vehicle = fixture.Vehicle with { Version = 2 }; break;
                case "actor": fixture.DriverVersion = 2; break;
                case "document": fixture.DocumentVersion = 2; break;
            }
        }
        fixture.DuringPlan = Change;
        var stale = await Assert.ThrowsAsync<ContractFailure>(() => service.CalculateAsync(Fixture.Driver,
            fixture.Request, "key", default));
        Assert.Equal(ErrorCodes.StaleVersion, stale.Code);
        Assert.Null(fixture.Stored);

        fixture = new Fixture();
        service = fixture.Service();
        var result = await service.CalculateAsync(Fixture.Driver, fixture.Request, "key", default);
        Change();
        stale = await Assert.ThrowsAsync<ContractFailure>(() => service.GetCurrentAsync(Fixture.Driver, result.Id, default));
        Assert.Equal(ErrorCodes.StaleVersion, stale.Code);
        Assert.Equal(1, fixture.PlannerCalls);
    }

    [Fact]
    public async Task PublicationCapsTtlAndPendingRecalculationPreservesStopIds()
    {
        var fixture = new Fixture();
        fixture.Cargo = fixture.Cargo with { ExpiresAt = fixture.GetUtcNow().AddMinutes(5) };
        var matching = fixture.Service();
        var result = await matching.CalculateAsync(Fixture.Driver, fixture.Request, "one", default);
        Assert.Equal(fixture.Cargo.ExpiresAt, result.ValidUntil);
        var recalculated = await matching.RecalculateAsync(result with { ValidUntil = fixture.GetUtcNow().AddSeconds(-1) }, default);
        Assert.Equal(result.Terms.TermsHash, recalculated.Terms.TermsHash);
        Assert.Equal(result.PlanHash, recalculated.PlanHash);
        Assert.Equal(result.ProposedRoute.Stops.Select(s => s.Stop.Id), recalculated.ProposedRoute.Stops.Select(s => s.Stop.Id));
        fixture.Toll = new(75, "RUB");
        var changed = await matching.RecalculateAsync(result, default);
        Assert.NotEqual(result.Terms.TermsHash, changed.Terms.TermsHash);
        Assert.Equal(75, changed.Economics.KnownCosts.Amount);
        fixture.Now = result.ValidUntil;
        var expired = await Assert.ThrowsAsync<ContractFailure>(() => matching.GetCurrentAsync(Fixture.Driver, result.Id, default));
        Assert.Equal(ErrorCodes.Expired, expired.Code);
    }

    [Fact]
    public async Task CancellationAndDeadlineReleaseTheSharedSlotWithoutSaving()
    {
        var fixture = new Fixture { WaitForCancellation = true };
        var matching = fixture.Service(new(DeadlineSeconds: 1));
        using var cancel = new CancellationTokenSource();
        var request = matching.CalculateAsync(Fixture.Driver, fixture.Request, "one", cancel.Token);
        Assert.Equal(1, fixture.PlannerCalls);
        var concurrent = await Assert.ThrowsAsync<ContractFailure>(() =>
            matching.CalculateAsync(Fixture.Driver, fixture.Request, "one", default));
        Assert.Equal(ErrorCodes.QuotaExceeded, concurrent.Code);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Null(fixture.Stored);
        var timeout = await Assert.ThrowsAsync<ContractFailure>(() =>
            matching.CalculateAsync(Fixture.Driver, fixture.Request, "one", default));
        Assert.Equal(ErrorCodes.NotFoundWithinBudget, timeout.Code);
        Assert.Null(fixture.Stored);
        fixture.WaitForCancellation = false;
        await matching.CalculateAsync(Fixture.Driver, fixture.Request, "one", default);
        Assert.NotNull(fixture.Stored);
    }

    [Fact]
    public void AbsoluteCostsKeepUnknownRatesAndKnownZeroDistinct()
    {
        var price = new Money(1000, "RUB");
        var route = SearchTests.Map.Result([new(55, 37), new(55, 37.05)]) with
        {
            Total = new(5000, 500), HasToll = true, KnownTollCost = new(50, "RUB")
        };
        var known = TripEconomics.CalculateTotal(price, new(10, 50, 5, 360, 36), route, 1000);
        Assert.Equal(155, known.KnownCosts.Amount);
        Assert.Equal(845, known.Profit?.Amount);
        var incomplete = TripEconomics.CalculateTotal(price, new(0, null, 0, null, 0),
            route with { KnownTollCost = null }, 1000);
        Assert.Equal(new[] { "Fuel", "Driving", "Toll" }, incomplete.MissingCosts.AsEnumerable());
        Assert.Equal(0, incomplete.KnownCosts.Amount);
        Assert.Equal(1000, incomplete.AfterKnownCosts.Amount);
        Assert.Null(incomplete.Profit);
    }

    private sealed class Fixture : TimeProvider, ICargoReadService, IVehicleReadService, IActorReader,
        IDocumentReader, ITripAvailabilityReader, IInitialTripPlanner, IPrimaryCargoStore
    {
        public static Guid Driver => SearchTests.Vehicle.DriverId;
        public CargoSnapshot Cargo = SearchTests.Cargo();
        public VehicleSpecSnapshot Vehicle = SearchTests.Vehicle;
        public DateTimeOffset Now = SearchTests.Start.AddMinutes(-10);
        public TripAvailability Busy = new(false, false);
        public bool Enabled = true;
        public int PlannerCalls;
        public long DriverVersion = 1;
        public long DocumentVersion = 1;
        public bool WaitForCancellation;
        public Money? Toll;
        public Action? DuringPlan;
        public StoredPrimaryCargo? Stored;
        public PrimaryCargoRequest Request => new(Cargo.Id, Vehicle.Id, new(new(55, 37), "Origin", "UTC"),
            SearchTests.Start, SearchTests.Start.AddHours(8), []);

        public override DateTimeOffset GetUtcNow() => Now;
        public PrimaryCargoMatching Service(PassBudget? budget = null) =>
            new(new(this, null!, this, this), this, this, this, this, new ExtremePointsStrategy(),
                new LoadPlanVerifier(), new SearchTests.Hash(), this, budget ?? new(), new(), this, new());
        public void ChangePiece(Piece piece) => Cargo = Cargo with { Pieces = [piece] };
        Task<CargoSnapshot?> ICargoReadService.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
            Task.FromResult<CargoSnapshot?>(Cargo);
        public Task<ImmutableArray<CargoSnapshot>> GetPublishedAsync(ImmutableArray<Guid> ids, CancellationToken ct) =>
            throw new NotSupportedException();
        Task<VehicleSpecSnapshot?> IVehicleReadService.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
            Task.FromResult<VehicleSpecSnapshot?>(Vehicle);
        Task<ActorSnapshot?> IActorReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
            Task.FromResult<ActorSnapshot?>(new(id, DriverVersion, Enabled, true, [BusinessRole.Driver]));
        Task<DocumentSnapshot?> IDocumentReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<DocumentEligibility?> GetEligibilityAsync(Guid driverId, Guid vehicleId, ReadMode mode, CancellationToken ct) =>
            Task.FromResult<DocumentEligibility?>(new(SearchTests.Id(41), DocumentVersion, SearchTests.Id(42), 1));
        public Task<TripAvailability> GetAsync(Guid driverId, Guid vehicleId, Window interval, CancellationToken ct) =>
            Task.FromResult(Busy);
        public async Task<RoutePlanSnapshot> BuildAsync(VehicleSpecSnapshot vehicle, CargoSnapshot cargo, ImmutableArray<Stop> stops,
            Window interval, ImmutableArray<Window> unavailable, CancellationToken ct)
        {
            PlannerCalls++;
            if (WaitForCancellation) await Task.Delay(Timeout.Infinite, ct);
            DuringPlan?.Invoke();
            var route = SearchTests.Map.Result([.. stops.Select(stop => stop.Visit.Place.Location)]);
            if (Toll is not null) route = route with { HasToll = true, KnownTollCost = Toll };
            return new(1, [.. stops.Select(stop => new TimedStop(stop, interval.Start.AddMinutes(10), interval.Start.AddMinutes(10)))],
                route, []);
        }
        public Task<StoredPrimaryCargo?> GetByIdAsync(Guid driver, Guid id, CancellationToken ct) => Task.FromResult(Stored);
        public Task<StoredPrimaryCargo?> GetByKeyAsync(Guid driver, string key, CancellationToken ct) => Task.FromResult(Stored);
        public Task<bool> TrySaveAsync(Guid driver, string key, StoredPrimaryCargo stored, CancellationToken ct)
        {
            Stored = stored;
            return Task.FromResult(true);
        }
    }
}
