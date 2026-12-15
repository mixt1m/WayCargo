using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Packing.Application;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

using Xunit.Abstractions;

namespace WayCargo.Matching.Tests;

public sealed class SearchTests(ITestOutputHelper output)
{
    internal static readonly DateTimeOffset Start = new(2031, 1, 1, 8, 0, 0, TimeSpan.Zero);
    internal static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    internal static VehicleSpecSnapshot Vehicle => new(Id(1), 1, Id(2), true, "Box",
        new(4000, 1000, 3000), new(0, 0, 1000, 3000), 100, 1100, null, 1000,
        [new(0, 500, 5000), new(4000, 500, 5000)], null, []);
    private static Visit Visit(int x, int service) => new(new(new(55, 37 + x / 100d), "private", "UTC"),
        new(Start, Start.AddHours(8)), service);
    internal static CargoSnapshot Cargo(int n = 10) => new(Id(n), 1, Id(3), CargoState.Published, Visit(1, 60),
        Visit(2, 60), [new(Id(100 + n), "Cuboid", new(1000, 1000, 1000), 100, 1, [Orientation.XYZ], false, null, true, null, [], [], true)],
        100, 1, new(18000, "RUB"), Start.AddDays(1));
    internal static TripSnapshot Trip()
    {
        Stop start = new(Id(4), StopKind.Start, StopState.Pending, null, null, Visit(0, 0), null);
        Stop end = new(Id(5), StopKind.End, StopState.Pending, null, null, Visit(4, 0), null);
        var route = Map.Result([start.Visit.Place.Location, end.Visit.Place.Location]);
        return new(Id(6), 1, Vehicle.DriverId, Vehicle.Id, TripState.Planned, start.Visit.Place.Location, Start, Start.AddHours(8),
            [], 50000, 7200, 0, new(12, 60, 8, 180, 90), new(1, [new(start,Start,Start),
                new(end,Start.AddSeconds(400),Start.AddSeconds(400))], route, [new(start.Id, end.Id, 100, 12)]), null, [], []);
    }

    internal sealed class Hash : IMatchingFingerprint { public string Sha256<T>(T value) => WireJson.Sha256(value); }
    internal sealed class Map : IRoutingProvider
    {
        internal int Matrices, Routes;
        internal bool Late, Unavailable, ChargeFirstPickup;
        internal static Leg Edge(Point a, Point b)
        {
            long length = (long)Math.Round(Math.Abs(a.Longitude - b.Longitude) * 100000);
            return new(length, length / (a.Longitude <= b.Longitude ? 10 : 5));
        }
        internal static RouteResult Result(ImmutableArray<Point> points)
        {
            var legs = points.Zip(points.Skip(1), Edge).ToImmutableArray();
            return new([.. points.Zip(points.Skip(1), (a, b) => ImmutableArray.Create(a,
                new Point((a.Latitude + b.Latitude) / 2 + 0.000123, (a.Longitude + b.Longitude) / 2), b))], legs,
                new(legs.Sum(l => l.DistanceMeters), legs.Sum(l => l.DrivingSeconds)), Territory.DomesticConfirmed,
                false, false, null, "synthetic-v1", null, []);
        }
        public Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct)
        {
            Routes++;
            var result = Result(request.Stops);
            if (ChargeFirstPickup && request.Stops[1] == Cargo().Pickup.Place.Location)
                result = result with { HasToll = true, KnownTollCost = new(8000, "RUB") };
            if (Late) result = result with { Legs = [.. result.Legs.Select(l => new Leg(l.DistanceMeters, 40000))] };
            return Task.FromResult(result);
        }
        public Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest request, CancellationToken ct)
        {
            Matrices++;
            if (Unavailable) throw new ContractFailure(ErrorCodes.ProviderUnavailable);
            return Task.FromResult(request.Sources.SelectMany((p, i) =>
                request.Targets.Select((q, j) => new Cell(i, j, Edge(p, q)))).ToImmutableArray());
        }
    }

    internal static InsertionSearch Search(Map map, int expansions = 100000) =>
        new(map, new ExtremePointsStrategy(), new LoadPlanVerifier(), new Hash(), TimeProvider.System, new(8, expansions));
    private static Task<RecommendationSnapshot> Compute(InsertionSearch search, CargoSnapshot? cargo = null,
        TripSnapshot? trip = null, CancellationToken ct = default) =>
        search.ComputeAsync(Id(20), Id(21), Id(22), Id(23), cargo ?? Cargo(), trip ?? Trip(), Vehicle, ct);

    [Fact]
    public async Task FlexibleFinishCutsTheReturnAndKeepsSignedChangesAndLegacyTerms()
    {
        var baseline = Trip();
        var original = baseline.CurrentRoute.Stops[^1].Stop.Visit.Place;
        var trip = baseline with { FlexibleFinish = new(original, 50) };
        var fixedResult = await Compute(Search(new()), trip: baseline);
        Assert.Equal(original, fixedResult.ProposedRoute.Stops[^1].Stop.Visit.Place);
        Assert.Null(fixedResult.FinishChange);
        var map = new Map();
        var search = Search(map);
        var moved = await Compute(search, trip: trip);
        Assert.Equal(new FinishChange(original, Cargo().Delivery.Place), moved.FinishChange);
        Assert.Equal(-2000, moved.AdditionalMeters);
        Assert.Equal(-200, moved.AdditionalDrivingSeconds);
        Assert.Equal(-80, moved.AdditionalTotalSeconds);
        Assert.Equal(new TripTime(-200, 0, 120, 0), moved.Time!.Change);
        Assert.Equal(moved.AdditionalTotalSeconds, moved.Time.Change.TotalSeconds);
        Assert.Equal(-14.40m, moved.Economics.Details!.Fuel);
        Assert.Equal(-10m, moved.Economics.Details.Driving);
        Assert.Equal(3m, moved.Economics.Details.ServiceWait);
        Assert.True(moved.Economics.KnownExtraCosts.Amount < 0);
        Assert.Equal(2, map.Matrices);
        Assert.Equal(2, map.Routes);
        Assert.Equal(moved.PlanHash, (await search.RecalculateAsync(moved, Cargo(), trip, Vehicle, default)).PlanHash);
        Assert.Equal(fixedResult.Terms, (await search.RecalculateAsync(fixedResult, Cargo(), trip, Vehicle, default)).Terms);
        Assert.DoesNotContain("finishChange", JsonSerializer.Serialize(fixedResult, WireJson.Options), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RevalidatesHistoricalTermsWithRoundedProviderTotals()
    {
        var trip = Trip();
        var route = trip.CurrentRoute.Route;
        trip = trip with
        {
            CurrentRoute = trip.CurrentRoute with { Route = route with { Total = route.Total with { DrivingSeconds = 401 } } }
        };
        var search = Search(new());
        var detail = await Compute(search, trip: trip);
        Assert.Equal(0, detail.AdditionalDrivingSeconds);
        Assert.Equal(120, detail.Time!.Change.TotalSeconds);

        var historical = detail with { Time = null };
        var legacy = await search.RecalculateAsync(historical, Cargo(), trip, Vehicle, default);
        Assert.Equal(-1, legacy.AdditionalDrivingSeconds);
        Assert.Equal(120, legacy.AdditionalTotalSeconds);
        Assert.Equal(legacy.Terms, (await search.RecalculateAsync(legacy, Cargo(), trip, Vehicle, default)).Terms);
    }

    [Fact]
    public async Task ActiveComparisonStartsAfterTheCompletedLeg()
    {
        var trip = Trip();
        var plan = trip.CurrentRoute;
        var from = Start.AddHours(1);
        var start = plan.Stops[0] with { Stop = plan.Stops[0].Stop with { State = StopState.Completed, ActualAt = Start } };
        var passed = new TimedStop(new(Id(90), StopKind.Waypoint, StopState.Completed, null, null, Visit(1, 0), from), from, from);
        var end = plan.Stops[^1] with { Arrival = from.AddSeconds(300), Departure = from.AddSeconds(300) };
        var route = Map.Result([start.Stop.Visit.Place.Location, passed.Stop.Visit.Place.Location, end.Stop.Visit.Place.Location]);
        trip = trip with
        {
            State = TripState.Active,
            StartForCalculation = from,
            OriginForCalculation = passed.Stop.Visit.Place.Location,
            CurrentRoute = plan with
            {
                Stops = [start, passed, end],
                Route = route with { Legs = route.Legs.SetItem(0, new(80_000, 3600)), Total = new(83_000, 3900) },
                Capacity = [new(start.Stop.Id, passed.Stop.Id, 100, 12), new(passed.Stop.Id, end.Stop.Id, 100, 12)]
            }
        };
        var result = await Compute(Search(new()), Cargo() with { Pickup = Visit(2, 60), Delivery = Visit(3, 60) }, trip);
        Assert.Equal([start, passed], result.ProposedRoute.Stops.Take(2));
        Assert.Equal(new Leg(80_000, 3600), result.ProposedRoute.Route.Legs[0]);
        Assert.Equal(new TripTime(300, 0, 0, 0), result.Time!.Baseline);
        Assert.Equal(new TripTime(300, 0, 120, 0), result.Time.Proposed);
        Assert.Equal(0, result.AdditionalMeters);
        Assert.Equal(3m, result.Economics.KnownExtraCosts.Amount);
        Assert.Equal(from, result.ProposedRoute.Metrics!.From);
        Assert.True(result.ProposedRoute.Metrics.IsRemaining);
    }

    [Fact]
    public async Task OverlappingLoadsCountEachServiceOnce()
    {
        var trip = Trip();
        var existing = SmallCargo(Cargo(81) with { Pickup = Visit(1, 120), Delivery = Visit(4, 180) });
        var added = SmallCargo(Cargo() with { Pickup = Visit(2, 60), Delivery = Visit(3, 60) });
        var start = trip.CurrentRoute.Stops[0].Stop;
        var end = trip.CurrentRoute.Stops[^1].Stop with { Visit = Visit(5, 0) };
        Stop pickup = new(Id(82), StopKind.Pickup, StopState.Pending, existing.Id, Id(85), existing.Pickup, null);
        Stop delivery = new(Id(83), StopKind.Delivery, StopState.Pending, existing.Id, Id(85), existing.Delivery, null);
        var route = Map.Result([start.Visit.Place.Location, pickup.Visit.Place.Location,
            delivery.Visit.Place.Location, end.Visit.Place.Location]);
        var timed = StopSchedule.Build([start, pickup, delivery, end], route.Legs, Start, trip.LatestEnd, []);
        trip = trip with
        {
            Commitments = [existing],
            CurrentRoute = new(1, timed, route, [new(start.Id, pickup.Id, 100, 12),
                new(pickup.Id, delivery.Id, 60, 11), new(delivery.Id, end.Id, 100, 12)])
        };
        var result = await Compute(Search(new()), added, trip);
        Assert.Equal([existing.Id, added.Id, added.Id, existing.Id],
            result.ProposedRoute.Stops.Where(stop => stop.Stop.CargoId.HasValue).Select(stop => stop.Stop.CargoId!.Value));
        Assert.Equal(300, result.Time!.Baseline.ServiceSeconds);
        Assert.Equal(420, result.Time.Proposed.ServiceSeconds);
        Assert.Equal(new TripTime(0, 0, 120, 0), result.Time.Change);

        static CargoSnapshot SmallCargo(CargoSnapshot cargo) =>
            cargo with { TotalMassKg = 40, Pieces = [cargo.Pieces[0] with { MassKg = 40 }] };
    }

    [Fact]
    public async Task FlexibleFinishUsesTheOriginalRadiusAndSharesTheFinalBudget()
    {
        var baseline = Trip();
        var firstEnd = baseline.CurrentRoute.Stops[^1].Stop;
        var trip = baseline with { FlexibleFinish = new(firstEnd.Visit.Place, 2) };
        var map = new Map();
        var limited = new InsertionSearch(map, new ExtremePointsStrategy(), new LoadPlanVerifier(),
            new Hash(), new FixedClock(), new(FinalVariants: 1));
        var partial = await Compute(limited, trip: trip);
        Assert.True(partial.SearchIncomplete);
        Assert.Null(partial.FinishChange);
        Assert.Equal(1, map.Routes);
        var moved = await Compute(Search(new()), trip: trip);
        Assert.NotNull(moved.FinishChange);
        var next = Cargo(11);
        next = next with
        {
            Pickup = Visit(1, 60) with { Window = new(Start.AddMinutes(8), Start.AddHours(7)) },
            Delivery = Visit(-1, 60)
        };
        // The second point is within 2 km of the moved finish and outside 2 km of the original.
        Assert.True(new FlexibleFinish(moved.FinishChange.Proposed, 2).Includes(next.Delivery.Place.Location));
        Assert.False(trip.FlexibleFinish!.Includes(next.Delivery.Place.Location));
        var subsequent = await Search(new()).ComputeAsync(Id(20), Id(31), Id(32), Id(33), next,
            trip with { CurrentRoute = moved.ProposedRoute, Commitments = [Cargo()], Version = 2 }, Vehicle, default);
        Assert.Equal(moved.FinishChange.Proposed, subsequent.ProposedRoute.Stops[^1].Stop.Visit.Place);
        Assert.Equal(moved.ProposedRoute.Stops.Select(s => s.Stop),
            subsequent.ProposedRoute.Stops.Where(s => s.Stop.CargoId != next.Id).Select(s => s.Stop));
    }

    [Fact]
    public async Task ActiveFlexibleFinishPreservesCompletedStopsAndTheProtectedLeg()
    {
        var trip = Trip();
        var start = trip.CurrentRoute.Stops[0] with
        {
            Stop = trip.CurrentRoute.Stops[0].Stop with { State = StopState.Completed, ActualAt = Start }
        };
        var stop = new Stop(Id(70), StopKind.Waypoint, StopState.Pending, null, null, Visit(1, 0), null);
        var end = trip.CurrentRoute.Stops[^1];
        var road = Map.Result([start.Stop.Visit.Place.Location, stop.Visit.Place.Location, end.Stop.Visit.Place.Location]);
        var waypoint = new TimedStop(stop, Start.AddSeconds(100), Start.AddSeconds(100));
        trip = trip with
        {
            State = TripState.Active,
            FlexibleFinish = new(end.Stop.Visit.Place, 50),
            OriginalFinish = end.Stop with { Id = trip.Id, Kind = StopKind.Waypoint },
            FrozenHorizonSeconds = 110,
            CurrentRoute = new(2, [start, waypoint, end], road,
                [new(start.Stop.Id, stop.Id, 100, 12), new(stop.Id, end.Stop.Id, 100, 12)])
        };
        var cargo = Cargo() with { Pickup = Visit(2, 60), Delivery = Visit(5, 60) };
        var result = await Compute(Search(new()), cargo, trip);
        Assert.NotNull(result.FinishChange);
        Assert.Equal([start, waypoint], result.ProposedRoute.Stops.Take(2));
        Assert.Equal(road.Lines[0], result.ProposedRoute.Route.Lines[0]);
        Assert.Equal(trip.OriginalFinish, Assert.Single(result.ProposedRoute.Stops.Where(s => s.Stop.Id == trip.Id)).Stop);
        Assert.Equal(cargo.Delivery.Place, result.ProposedRoute.Stops[^1].Stop.Visit.Place);
        var frozen = await Assert.ThrowsAsync<ContractFailure>(() =>
            Compute(Search(new()), cargo, trip with { FrozenHorizonSeconds = 410 }));
        Assert.Equal(ErrorCodes.NoRoute, frozen.Code);
    }

    [Theory]
    [InlineData(false, "Казань")]
    [InlineData(true, "Пестрецы")]
    public async Task MoscowKazanTripCanFinishAfterThePestretsyDelivery(bool flexible, string expected)
    {
        var trip = Trip();
        var start = At(trip.CurrentRoute.Stops[0].Stop.Visit, 55.7558, 37.6176, "Москва");
        var end = At(trip.CurrentRoute.Stops[^1].Stop.Visit, 55.7961, 49.1064, "Казань");
        var route = Map.Result([start.Place.Location, end.Place.Location]);
        var arrival = Start.AddSeconds(route.Total.DrivingSeconds);
        var stops = trip.CurrentRoute.Stops.SetItem(0, new(trip.CurrentRoute.Stops[0].Stop with { Visit = start }, Start, Start))
            .SetItem(1, new(trip.CurrentRoute.Stops[1].Stop with { Visit = end }, arrival, arrival));
        trip = trip with
        {
            OriginForCalculation = start.Place.Location,
            CurrentRoute = trip.CurrentRoute with { Stops = stops, Route = route },
            MaxExtraMeters = 200_000,
            FlexibleFinish = flexible ? new(end.Place, 50) : null,
            LatestEnd = Start.AddDays(3)
        };
        trip = trip with { CurrentRoute = trip.CurrentRoute with
        {
            Stops = [.. stops.Select(s => s with { Stop = s.Stop with { Visit = Extend(s.Stop.Visit) } })]
        } };
        trip = trip with { OriginalFinish = new(trip.Id, StopKind.Waypoint, StopState.Pending, null, null, Extend(end), null) };
        var cargo = Cargo();
        cargo = cargo with
        {
            Pickup = Extend(At(cargo.Pickup, 55.6789, 37.2636, "Одинцово")),
            Delivery = Extend(At(cargo.Delivery, 55.7531, 49.6545, "Пестрецы"))
        };
        var result = await Compute(Search(new()), cargo, trip with { MaxExtraSeconds = 86_400 });
        Assert.Equal(expected, result.ProposedRoute.Stops[^1].Stop.Visit.Place.DisplayAddress);
        Assert.Equal(flexible, result.FinishChange is not null);
        if (flexible)
            Assert.Equal(trip.OriginalFinish, Assert.Single(result.ProposedRoute.Stops.Where(s => s.Stop.Id == trip.Id)).Stop);
        else
            Assert.DoesNotContain(result.ProposedRoute.Stops, s => s.Stop.Id == trip.Id);
        Visit Extend(Visit visit) => visit with { Window = new(Start, trip.LatestEnd) };
        static Visit At(Visit visit, double latitude, double longitude, string name) =>
            visit with { Place = new(new(latitude, longitude), name, "Europe/Moscow") };
    }

    [Fact]
    public async Task IndependentFinishKeepsTheVisitAndItsWindowThroughSuccessiveAssignments()
    {
        var trip = Trip();
        var end = trip.CurrentRoute.Stops[^1];
        var visit = end.Stop.Visit with { Window = new(Start, Start.AddSeconds(510)), ServiceSeconds = 30 };
        var original = end.Stop with { Id = trip.Id, Kind = StopKind.Waypoint, Visit = visit };
        trip = trip with
        {
            FlexibleFinish = new(visit.Place, 50),
            OriginalFinish = original,
            CurrentRoute = trip.CurrentRoute with { Stops = trip.CurrentRoute.Stops.SetItem(1,
                end with { Stop = end.Stop with { Visit = visit }, Departure = end.Arrival.AddSeconds(30) }) }
        };
        var cargo = Cargo() with { Delivery = Visit(5, 60) };
        var map = new Map();
        var search = Search(map);
        var first = await Compute(search, cargo, trip);
        var waypoint = Assert.Single(first.ProposedRoute.Stops.Where(s => s.Stop.Id == trip.Id));
        Assert.Equal(original, waypoint.Stop);
        Assert.Equal(30, (waypoint.Departure - waypoint.Arrival).TotalSeconds);
        Assert.True(waypoint.Departure <= visit.Window.End);
        Assert.True(first.ProposedRoute.Stops[^1].Departure > visit.Window.End);
        Assert.Equal(new Leg(0, 0), first.ProposedRoute.Route.Legs[^1]);
        Assert.Equal(2, map.Matrices);
        Assert.Equal(first.PlanHash, (await search.RecalculateAsync(first, cargo, trip, Vehicle, default)).PlanHash);

        var next = Cargo(11) with { Pickup = Visit(5, 60) with { Window = new(Start.AddSeconds(650), trip.LatestEnd) },
            Delivery = Visit(6, 60) };
        var subsequent = await search.ComputeAsync(null, Id(31), Id(32), Id(33), next,
            trip with { CurrentRoute = first.ProposedRoute, Commitments = [cargo], Version = 2 }, Vehicle, default);
        Assert.NotNull(subsequent.FinishChange);
        Assert.Equal(original, Assert.Single(subsequent.ProposedRoute.Stops.Where(s => s.Stop.Id == trip.Id)).Stop);
        Assert.Equal(next.Delivery.Place, subsequent.ProposedRoute.Stops[^1].Stop.Visit.Place);

        var late = cargo with { Pickup = cargo.Pickup with { Window = new(Start.AddSeconds(460), trip.LatestEnd) } };
        var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            Compute(Search(new()), late, trip with { MaxExtraMeters = 3_000 }));
        Assert.Equal(ErrorCodes.NoRoute, failure.Code);
    }

    [Fact]
    public async Task LegacyMovedRecommendationIsStaleAndFuturePlanningRestoresTheVisit()
    {
        var trip = Trip();
        var end = trip.CurrentRoute.Stops[^1].Stop;
        trip = trip with { FlexibleFinish = new(end.Visit.Place, 50) };
        var search = Search(new());
        var legacy = await Compute(search, trip: trip);
        Assert.NotNull(legacy.FinishChange);
        var original = end with { Id = trip.Id, Kind = StopKind.Waypoint };
        trip = trip with { OriginalFinish = original };
        Assert.False(trip.PreservesOriginalFinish(legacy.ProposedRoute));
        var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
            search.RecalculateAsync(legacy, Cargo(), trip, Vehicle, default));
        Assert.Equal(ErrorCodes.TermsChanged, failure.Code);

        var next = Cargo(11) with { Pickup = Visit(3, 60), Delivery = Visit(5, 60) };
        var historical = trip with { CurrentRoute = legacy.ProposedRoute, Commitments = [Cargo()], Version = 2 };
        var result = await search.ComputeAsync(null, Id(31), Id(32), Id(33), next, historical, Vehicle, default);
        Assert.Equal(original, Assert.Single(result.ProposedRoute.Stops.Where(s => s.Stop.Id == trip.Id)).Stop);
        Assert.Equal(legacy.ProposedRoute.Stops.Where(s => s.Stop.CargoId.HasValue).Select(s => s.Stop),
            result.ProposedRoute.Stops.Where(s => s.Stop.CargoId == Cargo().Id).Select(s => s.Stop));
    }

    [Fact]
    public async Task RevalidationKeepsStopIdsAndRebuildsTermsAfterTtl()
    {
        var search = Search(new());
        var first = await Compute(search);
        var legacy = JsonSerializer.Serialize(first, WireJson.Options);
        Assert.DoesNotContain("\"source\"", legacy, StringComparison.Ordinal);
        Assert.Equal(RecommendationSource.Automatic,
            JsonSerializer.Deserialize<RecommendationSnapshot>(legacy, WireJson.Options)!.Source);
        Assert.Equal([StopKind.Start, StopKind.Pickup, StopKind.Delivery, StopKind.End],
            first.ProposedRoute.Stops.Select(s => s.Stop.Kind));
        Assert.Equal(0, first.ProposedRoute.Capacity[1].RemainingKg);
        var expired = first with { ValidUntil = DateTimeOffset.UnixEpoch };
        var same = await search.RecalculateAsync(expired, Cargo(), Trip(), Vehicle, default);
        Assert.Equal(first.PlanHash, same.PlanHash);
        Assert.Equal(first.Terms.TermsHash, same.Terms.TermsHash);
        var largerRadius = await search.RecalculateAsync(expired, Cargo(),
            Trip() with { Version = 2, SearchRadiusMeters = 500_000 }, Vehicle, default);
        Assert.Equal(first.Terms, largerRadius.Terms);
        Assert.NotEqual(first.PlanHash, largerRadius.PlanHash);
        Assert.Equal(2, largerRadius.Inputs.TripVersion);
        var changed = await search.RecalculateAsync(expired, Cargo() with { Version = 2, OfferPrice = new(123, "RUB") },
            Trip(), Vehicle, default);
        Assert.NotEqual(first.Terms.TermsHash, changed.Terms.TermsHash);
        Assert.NotEqual(first.PlanHash, changed.PlanHash);
    }

    [Theory]
    [InlineData(0, 7200)]
    [InlineData(50000, 0)]
    public async Task LargeSearchRadiusDoesNotOverrideDetourOrTimeLimits(long maxMeters, long maxSeconds)
    {
        var cargo = Cargo();
        cargo = cargo with { Pickup = cargo.Delivery, Delivery = cargo.Pickup };
        var trip = Trip() with { SearchRadiusMeters = 500_000, MaxExtraMeters = maxMeters, MaxExtraSeconds = maxSeconds };
        var failure = await Assert.ThrowsAsync<ContractFailure>(() => Compute(Search(new()), cargo, trip));
        Assert.Equal(ErrorCodes.NoRoute, failure.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveLoadedTripCanAddAfterDelivery(bool manual)
    {
        var search = Search(new());
        var first = await Compute(search);
        var stops = first.ProposedRoute.Stops.Select((s, i) => i < 2 ?
            s with { Stop = s.Stop with { State = StopState.Completed, ActualAt = s.Departure } } : s).ToImmutableArray();
        var trip = Trip() with
        {
            Version = 4,
            State = TripState.Active,
            StartForCalculation = stops[1].Departure,
            OriginForCalculation = stops[1].Stop.Visit.Place.Location,
            CurrentRoute = first.ProposedRoute with { Stops = stops },
            Commitments = [Cargo()],
            Onboard = [first.Packing.Steps[0].Placement],
            CurrentPacking = first.Packing
        };
        var (second, comparison) = await search.ComputeWithComparisonAsync(manual ? null : Id(30), Id(31), Id(32), Id(33),
            Cargo(11), trip, Vehicle, default);
        Assert.Equal(manual ? RecommendationSource.Manual : RecommendationSource.Automatic, second.Source);
        Assert.Equal(stops.Take(2), second.ProposedRoute.Stops.Take(2));
        Assert.Equal([Id(10), Id(11), Id(11)], second.Packing.Steps.Select(s => s.Move.CargoId));
        Assert.Equal(first.Packing.Steps[0].Placement, second.Packing.Steps[0].Placement);
        Assert.NotNull(comparison);
        var remaining = stops.Skip(2).Select(s => s.Stop.Visit.Place.Location).Prepend(trip.OriginForCalculation);
        Assert.Equal(remaining, comparison.Stops);
        Assert.Equal(Map.Result([.. remaining]).Lines.SelectMany(line => line), comparison.Baseline.SelectMany(line => line));
        Assert.Equal(comparison.Baseline[0][0], comparison.Proposal[0][0]);
        Assert.Equal(comparison.Baseline[^1][^1], comparison.Proposal[^1][^1]);
        Assert.NotEqual(second.ProposedRoute.Route.Lines[0][0], comparison.Proposal[0][0]);
        Assert.Equal(second.ProposedRoute.Route.Lines.Skip(1).SelectMany(line => line), comparison.Proposal.SelectMany(line => line));
    }

    [Fact]
    public async Task CheapAndExactFiltersAndInterruptions()
    {
        var map = new Map();
        async Task Fails(string code, Task<RecommendationSnapshot> task) =>
            Assert.Equal(code, (await Assert.ThrowsAsync<ContractFailure>(() => task)).Code);
        await Fails(ErrorCodes.ProvenInfeasible, Compute(Search(map), Cargo() with { TotalMassKg = 101 }));
        Assert.Equal(0, map.Matrices);
        await Fails(ErrorCodes.NotFoundWithinBudget, Compute(Search(map, 0)));
        Assert.Equal(0, map.Routes);
        map.Late = true;
        await Fails(ErrorCodes.NoRoute, Compute(Search(map)));
        Assert.Equal(1, map.Routes);
        map.Unavailable = true;
        await Fails(ErrorCodes.ProviderUnavailable, Compute(Search(map)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Compute(Search(map), ct: new(true)));
    }

    [Fact]
    public void CostsAreIncrementalAndUnknownIsPreserved()
    {
        var route = Trip().CurrentRoute.Route;
        var next = route with
        {
            Total = new(route.Total.DistanceMeters + 100000, route.Total.DrivingSeconds + 3600),
            HasToll = true,
            KnownTollCost = new(1000, "RUB")
        };
        var costs = new CostProfile(10, 100, 10, 1000, 500);
        var complete = TripEconomics.Calculate(Cargo().OfferPrice, costs, route, next, 7200);
        Assert.Equal(4500, complete.KnownExtraCosts.Amount);
        Assert.Equal(13500, complete.ExtraProfit!.Amount);
        var partial = TripEconomics.Calculate(Cargo().OfferPrice, costs with { RubPerLiter = null }, route,
            next with { KnownTollCost = null }, 7200);
        Assert.Equal(2500, partial.KnownExtraCosts.Amount);
        Assert.Null(partial.ExtraProfit);
        Assert.Equal<string>(["Fuel", "Toll"], partial.MissingCosts);
        Assert.Equal(15500, partial.AfterKnownCosts!.Amount);
        Assert.Null(partial.Details!.Fuel);
        Assert.Null(partial.Details.Toll);
        var unknown = TripEconomics.Calculate(Cargo().OfferPrice, new(null, null, null, null, null), route,
            next with { KnownTollCost = new(1000, "USD") }, 7200);
        Assert.Equal(5, unknown.MissingCosts.Length);
        Assert.Null(unknown.AfterKnownCosts);
        var zero = TripEconomics.Calculate(Cargo().OfferPrice, new(0, 0, 0, 0, 0), route, route, 0);
        Assert.Empty(zero.MissingCosts);
        Assert.Equal(0m, zero.Details!.Toll);
        Assert.Equal(0m, zero.Details.Fuel);
    }

    [Fact]
    public async Task ExactTollChangesWinningInsertionAndTtlComesFromSettings()
    {
        var map = new Map { ChargeFirstPickup = true };
        var trip = Trip();
        var middle = new Stop(Id(70), StopKind.Waypoint, StopState.Pending, null, null, Visit(3, 0), null);
        var stops = trip.CurrentRoute.Stops.Insert(1, new(middle, Start.AddSeconds(300), Start.AddSeconds(300)));
        trip = trip with
        {
            CurrentRoute = trip.CurrentRoute with
            {
                Stops = stops,
                Capacity = [new(stops[0].Stop.Id, middle.Id, 100, 12), new(middle.Id, stops[2].Stop.Id, 100, 12)],
                Route = Map.Result(
            [.. stops.Select(s => s.Stop.Visit.Place.Location)])
            }
        };
        var search = new InsertionSearch(map, new ExtremePointsStrategy(), new LoadPlanVerifier(),
            new Hash(), new FixedClock(), new(RecommendationTtlSeconds: 77));
        var exact = await Compute(search, trip: trip);
        Assert.True(map.Routes >= 2);
        Assert.Equal(middle.Id, exact.ProposedRoute.Stops[1].Stop.Id);
        Assert.Equal(Start.AddSeconds(77), exact.ValidUntil);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Start;
    }

    [Fact]
    public void ExtremeEconomicsFailsExplicitlyAndLongDifferencesDoNotWrap()
    {
        var route = Trip().CurrentRoute.Route;
        var huge = route with { Total = new(long.MaxValue, long.MaxValue) };
        var failure = Assert.Throws<ContractFailure>(() => TripEconomics.Calculate(Cargo().OfferPrice,
            new(999_999_999_999_999.99m, 999_999_999_999_999.99m, 0, 0, 0), route, huge, long.MinValue));
        Assert.Equal(ErrorCodes.InvalidInput, failure.Code);
        var zero = TripEconomics.Calculate(Cargo().OfferPrice, new(0, 0, 0, 0, 0), route, huge, long.MinValue);
        Assert.Equal(0, zero.KnownExtraCosts.Amount);
        Assert.Equal(Cargo().OfferPrice, zero.ExtraProfit);
        var baseline = route with { Total = new(0, 0) };
        var timeOnly = baseline with { Total = new(0, long.MaxValue) };
        var waiting = TripEconomics.Calculate(new(0, "RUB"), new(0, 0, 0, 0, .01m),
            baseline, timeOnly, long.MinValue);
        Assert.Equal(decimal.Round(((decimal)long.MinValue - long.MaxValue) * .01m / 3600, 2),
            waiting.KnownExtraCosts.Amount);
        var freeFuel = TripEconomics.Calculate(new(0, "RUB"), new(999_999_999_999_999.99m, 0, 0, 0, 0),
            baseline, huge, 0);
        Assert.Equal(0, freeFuel.KnownExtraCosts.Amount);
        var toll = huge with { HasToll = true, KnownTollCost = new(decimal.MaxValue, "RUB") };
        Assert.Equal(ErrorCodes.InvalidInput, Assert.Throws<ContractFailure>(() =>
            TripEconomics.Calculate(Cargo().OfferPrice, new(0, 0, 0, 0, 0), route, toll, 0)).Code);
    }

    [Fact]
    public async Task ManualReviewIsNotOverwrittenByLaterPhysicalFailure()
    {
        var trip = Trip();
        var middle = new Stop(Id(70), StopKind.Waypoint, StopState.Pending, null, null, Visit(3, 0), null);
        var stops = trip.CurrentRoute.Stops.Insert(1, new(middle, Start.AddSeconds(300), Start.AddSeconds(300)));
        trip = trip with { CurrentRoute = trip.CurrentRoute with { Stops = stops,
            Capacity = [new(stops[0].Stop.Id, middle.Id, 100, 12), new(middle.Id, stops[2].Stop.Id, 100, 12)],
            Route = Map.Result([.. stops.Select(s => s.Stop.Visit.Place.Location)]) } };
        var search = new InsertionSearch(new Map(), new MixedSolver(), new LoadPlanVerifier(),
            new Hash(), new FixedClock(), new());
        Assert.Equal(ErrorCodes.NeedsManualReview,
            (await Assert.ThrowsAsync<ContractFailure>(() => Compute(search, trip: trip))).Code);
    }

    [Fact]
    public async Task VariantLimitDoesNotClaimPhysicalImpossibility()
    {
        var search = new InsertionSearch(new Map(), new ExtremePointsStrategy(), new LoadPlanVerifier(),
            new Hash(), new FixedClock(), new(FinalVariants: 0));
        Assert.Equal(ErrorCodes.NotFoundWithinBudget,
            (await Assert.ThrowsAsync<ContractFailure>(() => Compute(search))).Code);
    }

    private sealed class MixedSolver : ILoadFeasibilityStrategy
    {
        private int calls;
        public PackingResult Solve(PackingInput input, int maxExpansions, CancellationToken ct) =>
            new(++calls == 1 ? PackingStatus.NeedsManualReview : PackingStatus.ProvenInfeasible, null, []);
    }

    [Fact]
    public async Task MeasureBoundedSearch()
    {
        var map = new Map();
        var search = Search(map);
        for (int i = 0; i < 10; i++) await Compute(search);
        double[] samples = new double[100];
        for (int i = 0; i < samples.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await Compute(search);
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(samples);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"samples=100 warmup=10 p50={samples[49]:F3}ms p95={samples[94]:F3}ms p99={samples[98]:F3}ms matrix={map.Matrices} routing={map.Routes}"));
    }
}
