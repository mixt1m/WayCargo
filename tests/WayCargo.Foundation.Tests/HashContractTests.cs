using System.Collections.Immutable;
using System.Text.Json;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Foundation.Tests;

public sealed class HashContractTests
{
    [Fact]
    public void TermsAndPlanV1MatchFrozenUtf8AndSha256Vectors()
    {
        var (recommendation, cargo, trip, vehicle) = Example();
        ImmutableArray<Guid> newStops = [Id(6)];
        AssertVector("terms-v1.json", "77187902473f83146669fcc7c4b5b83596356ee6f3b9a63443a4e3475036e3a0",
            TermsHashInput.Create(recommendation, cargo, trip, vehicle, newStops));
        AssertVector("plan-v1.json", "0491831e9d2fbd1c729fd3be02014b33cf3c1042ee0729e46eccfe569f7d157c",
            PlanHashInput.Create(recommendation.Inputs, recommendation.ProposedRoute, recommendation.Packing, newStops));
    }

    [Fact]
    public void NewOrderIdAndSetOrderDoNotChangeEitherHash()
    {
        var (recommendation, cargo, trip, vehicle) = Example();
        var route = recommendation.ProposedRoute;
        var stop = route.Stops[0];
        var assigned = route with { Stops = [stop with { Stop = stop.Stop with { OrderId = Id(8) } }] };
        var changed = recommendation with { ProposedRoute = assigned, Warnings = ["a", "z", "a"] };
        ImmutableArray<Guid> newStops = [Id(6)];
        Assert.Equal(WireJson.Sha256(TermsHashInput.Create(recommendation, cargo, trip, vehicle, newStops)),
            WireJson.Sha256(TermsHashInput.Create(changed, cargo, trip, vehicle, newStops)));
        Assert.Equal(WireJson.Sha256(PlanHashInput.Create(recommendation.Inputs, route, recommendation.Packing, newStops)),
            WireJson.Sha256(PlanHashInput.Create(recommendation.Inputs, assigned, recommendation.Packing, newStops)));
        Assert.NotEqual(WireJson.Sha256(PlanHashInput.Create(recommendation.Inputs, route, recommendation.Packing, [])),
            WireJson.Sha256(PlanHashInput.Create(recommendation.Inputs, assigned, recommendation.Packing, [])));
    }

    [Fact]
    public void NewAggregateVersionChangesPlanAndPromisedSecondChangesTerms()
    {
        var (recommendation, cargo, trip, vehicle) = Example();
        var route = recommendation.ProposedRoute;
        var stop = route.Stops[0];
        ImmutableArray<Guid> newStops = [stop.Stop.Id];
        var originalPlan = PlanHashInput.Create(recommendation.Inputs, route, recommendation.Packing, newStops);
        var originalTerms = TermsHashInput.Create(recommendation, cargo, trip, vehicle, newStops);
        var later = route with { Stops = [stop with { Arrival = stop.Arrival.AddSeconds(1) }] };
        var sameSecond = route with { Stops = [stop with { Arrival = stop.Arrival.AddTicks(1) }] };

        Assert.NotEqual(WireJson.Sha256(originalPlan),
            WireJson.Sha256(PlanHashInput.Create(recommendation.Inputs with { CargoVersion = 8 }, route,
                recommendation.Packing, newStops)));
        Assert.NotEqual(WireJson.Sha256(originalTerms),
            WireJson.Sha256(TermsHashInput.Create(recommendation with { ProposedRoute = later }, cargo, trip, vehicle, newStops)));
        Assert.Equal(WireJson.Sha256(originalTerms),
            WireJson.Sha256(TermsHashInput.Create(recommendation with { ProposedRoute = sameSecond }, cargo, trip, vehicle, newStops)));
        Assert.NotEqual(WireJson.Sha256(originalPlan),
            WireJson.Sha256(PlanHashInput.Create(recommendation.Inputs, sameSecond, recommendation.Packing, newStops)));
    }

    [Fact]
    public async Task RecommendationPortDistinguishesSnapshotAbsenceFailureAndCancellation()
    {
        var (snapshot, cargo, trip, vehicle) = Example();
        Guid driver = snapshot.Terms.DriverId;
        using CancellationTokenSource cancellation = new();
        CancellationToken ct = cancellation.Token;
        IRecommendationReader reader = new StoredRecommendation(snapshot);

        var restored = Assert.IsType<RecommendationSnapshot>(await reader.GetAsync(snapshot.Id, driver, ct));
        Assert.Equal(snapshot.Inputs, restored.Inputs);
        Assert.Equal(snapshot.AdditionalMeters, restored.AdditionalMeters);
        Assert.Equal(snapshot.Packing.Steps.ToArray(), restored.Packing.Steps.ToArray());
        Assert.Equal(WireJson.Sha256(TermsHashInput.Create(snapshot, cargo, trip, vehicle, [Id(6)])),
            WireJson.Sha256(TermsHashInput.Create(restored, cargo, trip, vehicle, [Id(6)])));
        Assert.Null(await reader.GetAsync(snapshot.Id, snapshot.Terms.ShipperId, ct));

        IRecommendationReader unavailable = new StoredRecommendation(snapshot, available: false);
        ContractFailure failure = await Assert.ThrowsAsync<ContractFailure>(
            () => unavailable.GetAsync(snapshot.Id, driver, ct));
        Assert.Equal(ErrorCodes.ProviderUnavailable, failure.Code);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.GetAsync(snapshot.Id, driver, ct));
    }

    private static void AssertVector<T>(string file, string sha256, T value)
    {
        byte[] expected = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", file));
        Assert.Equal(expected, WireJson.SerializeCanonical(value));
        Assert.Equal(sha256, WireJson.Sha256(value));
    }

    private static (RecommendationSnapshot, CargoSnapshot, TripSnapshot, VehicleSpecSnapshot) Example()
    {
        DateTimeOffset start = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset end = start.AddHours(1);
        Point point = new(55.5, 37.5);
        Window window = new(start, end);
        Visit visit = new(new Place(point, "Synthetic address", "Europe/Moscow"), window, 60);
        Money price = new(18000m, "RUB");
        Piece piece = new(Id(7), "Cuboid", new SizeMm(1, 1, 1), 0.0010m, 0.000000001m,
            [Orientation.ZYX, Orientation.XYZ], false, null, true, null, ["z", "a"], [], true);
        CargoSnapshot cargo = new(Id(1), 7, Id(5), CargoState.Published, visit, visit, [piece],
            piece.MassKg, piece.VolumeM3, price, end);
        VehicleSpecSnapshot vehicle = new(Id(3), 3, Id(4), true, "Box", null, null, 1000, 2000, null,
            null, [], null, ["z", "a"]);
        Leg leg = new(100, 30);
        RouteResult route = new([[point, new Point(56, 38)]], [leg], leg, Territory.DomesticConfirmed,
            null, false, new Money(0, "RUB"), "r1", null, ["z", "a"]);
        Stop stop = new(Id(6), StopKind.Pickup, StopState.Pending, cargo.Id, null, visit, null);
        RoutePlanSnapshot proposal = new(13, [new TimedStop(stop, start.AddTicks(1234567), end)], route, []);
        TripSnapshot trip = new(Id(2), 12, vehicle.DriverId, vehicle.Id, TripState.Planned, point, start, end,
            [], 50000, 7200, 1800, new CostProfile(null, null, null, null, null),
            proposal with { Version = 12 }, null, [], []);
        PackingPlan packing = new("p1", "fixture",
            [new PackingStep(new Move(stop.Id, cargo.Id, piece.Id, LoadOperation.Pickup),
                new Placement(piece.Id, 0, 1, 2, Orientation.XYZ))]);
        OfferTerms terms = new(cargo.Id, trip.Id, vehicle.Id, vehicle.DriverId, cargo.ShipperId, price, window, window, "");
        RecommendationSnapshot recommendation = new(Id(9), Id(10), end, new Inputs(7, 12, 3, "r1", "p1"),
            terms, proposal, packing, 9007199254740993, 60, 120,
            new Economics(new Money(4500, "RUB"), null, ["toll", "fuel"]), "", ["z", "a"]);
        return (recommendation, cargo, trip, vehicle);
    }

    private static Guid Id(int suffix) => Guid.Parse($"019afa1b-235e-7001-8000-{suffix:D12}");

    private sealed class StoredRecommendation(RecommendationSnapshot snapshot, bool available = true)
        : IRecommendationReader
    {
        private readonly byte[] _stored = WireJson.SerializeCanonical(snapshot);

        public Task<RecommendationSnapshot?> GetAsync(Guid recommendationId, Guid driverId, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                return Task.FromCanceled<RecommendationSnapshot?>(ct);
            }

            if (!available)
            {
                return Task.FromException<RecommendationSnapshot?>(
                    new ContractFailure(ErrorCodes.ProviderUnavailable, recommendationId));
            }

            return Task.FromResult(recommendationId == snapshot.Id && driverId == snapshot.Terms.DriverId
                ? JsonSerializer.Deserialize<RecommendationSnapshot>(_stored, WireJson.Options)
                : null);
        }
    }
}
