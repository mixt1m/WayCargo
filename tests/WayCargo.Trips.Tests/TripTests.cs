using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Tests;

public sealed class TripTests
{
    internal static readonly DateTimeOffset Start = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CostProfileAcceptsZeroUnknownAndBoundaryButRejectsInvalidRates()
    {
        var input = Spec(Guid.NewGuid());
        Assert.NotNull(Trip.Create(Guid.NewGuid(), input with { Costs = new(null, 0, 999_999_999_999_999.99m, 0, null) }));
        foreach (var rate in new[] { -.01m, .001m, 1_000_000_000_000_000m })
            Assert.Equal(ErrorCodes.InvalidInput, Assert.Throws<ContractFailure>(() =>
                Trip.Create(Guid.NewGuid(), input with { Costs = new(rate, 0, 0, 0, 0) })).Code);
    }

    [Fact]
    public void ScheduleHonorsServiceWindowWaitingAndUnavailableIntervals()
    {
        var input = Spec(Guid.NewGuid()) with
        {
            Unavailable = [new(Start.AddMinutes(25), Start.AddMinutes(40))],
            Stops =
            [
                new(null, StopKind.Start, VisitAt(55, 37, Start, Start.AddMinutes(15), 600)),
                new(null, StopKind.Break, VisitAt(56, 38, Start.AddMinutes(70), Start.AddMinutes(95), 1200)),
                new(null, StopKind.End, VisitAt(57, 39, Start, Start.AddHours(3), 0))
            ]
        };
        var draft = Trip.Create(Guid.NewGuid(), input);
        var stops = Stops(draft);
        var route = Route([.. stops.Select(stop => stop.Visit.Place.Location)]);
        var plan = TripSchedule.Build(1, stops, route, Start, input.LatestEnd, input.Unavailable, []);
        Assert.Equal(Start.AddMinutes(60), plan.Stops[1].Arrival);
        Assert.Equal(Start.AddMinutes(90), plan.Stops[1].Departure);
        Assert.Equal(Start.AddMinutes(110), plan.Stops[2].Arrival);
        Assert.Equal(600, plan.Stops[1].Timing!.WindowWaitSeconds);
        Assert.Equal(0, plan.Stops[1].Timing!.SlotWaitSeconds);
        Assert.Equal(new TripTime(2400, 600, 600, 3000), plan.Metrics!.Time);
        var failure = Assert.Throws<ContractFailure>(() =>
            TripSchedule.Build(1, stops, route, Start, Start.AddMinutes(100), input.Unavailable, []));
        Assert.Equal(ErrorCodes.NoRoute, failure.Code);
    }

    [Theory]
    [InlineData(0, 5340)]
    [InlineData(125, 5339)]
    public void ScheduleRecordsWindowAndSlotWaitAndCompletesAtTheWindowBoundary(int milliseconds, long windowWait)
    {
        var departure = Start.AddHours(-6).AddMinutes(11).AddMilliseconds(milliseconds);
        var arrival = departure.AddMinutes(20);
        var opens = Start.AddHours(-4);
        var afterBreak = opens.AddMinutes(20);
        var end = afterBreak.AddMinutes(30);
        var origin = new Stop(Guid.NewGuid(), StopKind.Start, StopState.Pending, null, null,
            VisitAt(55, 37, departure, end, 0), null);
        var pickup = new Stop(Guid.NewGuid(), StopKind.Pickup, StopState.Pending, Guid.NewGuid(), null,
            VisitAt(56, 38, opens, end, 1800), null);
        var route = Route([origin.Visit.Place.Location, pickup.Visit.Place.Location]);

        var beforeBreak = TripSchedule.Build(1, [origin, pickup], route, departure, end, [], []);
        Assert.Equal(arrival, beforeBreak.Stops[1].Arrival);
        Assert.Equal(opens, beforeBreak.Stops[1].Timing!.ServiceStart);
        Assert.Equal(windowWait, beforeBreak.Stops[1].Timing!.WaitingSeconds);
        Assert.Equal(opens.AddMinutes(30), beforeBreak.Stops[1].Departure);

        var plan = TripSchedule.Build(1, [origin, pickup], route, departure, end,
            [new(opens.AddMinutes(10), afterBreak)], []);
        var timing = plan.Stops[1].Timing!;
        Assert.Equal(windowWait, timing.WindowWaitSeconds);
        Assert.Equal(1200, timing.SlotWaitSeconds);
        Assert.Equal(afterBreak, timing.ServiceStart);
        Assert.Equal(end, timing.ServiceEnd);
        Assert.Equal(end, plan.Stops[1].Departure);
        Assert.Equal(new TripTime(1200, windowWait + 1200, 1800, 0), plan.Metrics!.Time);
    }

    [Fact]
    public async Task InitialTripSchedulesWaitingAndRestAndRejectsLateService()
    {
        var ports = new TestPorts();
        var planner = new TripPlanner(ports);
        var end = Start.AddHours(3);
        var pickup = VisitAt(56, 38, Start.AddMinutes(25), end, 300);
        var delivery = VisitAt(57, 39, Start, end, 300);
        CargoSnapshot cargo = new(Guid.NewGuid(), 1, ports.Shipper, CargoState.Published, pickup, delivery,
            [], 10, 1, new(1000, "RUB"), end);
        ImmutableArray<Stop> stops =
        [
            new(Guid.NewGuid(), StopKind.Start, StopState.Pending, null, null, VisitAt(55, 37, Start, end, 0), null),
            new(Guid.NewGuid(), StopKind.Pickup, StopState.Pending, cargo.Id, null, pickup, null),
            new(Guid.NewGuid(), StopKind.Delivery, StopState.Pending, cargo.Id, null, delivery, null),
            new(Guid.NewGuid(), StopKind.End, StopState.Pending, null, null, delivery with { ServiceSeconds = 0 }, null)
        ];
        ImmutableArray<Window> unavailable = [new(Start.AddMinutes(35), Start.AddMinutes(50))];
        var plan = await planner.BuildAsync(ports.Spec, cargo, stops, new(Start, end), unavailable, default);
        Assert.Equal(1, ports.RouteCalls);
        Assert.Equal(Start.AddMinutes(20), plan.Stops[1].Arrival);
        Assert.Equal(Start.AddMinutes(30), plan.Stops[1].Departure);
        Assert.Equal(Start.AddMinutes(70), plan.Stops[2].Arrival);
        Assert.Equal(Start.AddMinutes(75), plan.Stops[^1].Departure);
        Assert.Equal(new Leg(0, 0), plan.Route.Legs[^1]);
        Assert.Equal(new TripTime(2400, 300, 600, 1200), plan.Metrics!.Time);
        var narrow = stops.SetItem(1, stops[1] with { Visit = pickup with { Window = new(Start.AddMinutes(25), Start.AddMinutes(29)) } });
        foreach (var (sequence, latestEnd) in new[] { (narrow, end), (stops, Start.AddMinutes(74)) })
        {
            var failure = await Assert.ThrowsAsync<ContractFailure>(() =>
                planner.BuildAsync(ports.Spec, cargo, sequence, new(Start, latestEnd), unavailable, default));
            Assert.Equal(ErrorCodes.NoRoute, failure.Code);
        }
        var stationary = stops.Select(stop => stop with { Visit = stop.Visit with { Place = pickup.Place } }).ToImmutableArray();
        var local = await planner.BuildAsync(ports.Spec, cargo, stationary, new(Start, end), [], default);
        Assert.Equal(3, ports.RouteCalls);
        Assert.Equal(new Leg(0, 0), local.Route.Total);
    }

    [Fact]
    public void ControlledTransitionsPreserveStopIdsAndVersions()
    {
        var draft = Trip.Create(Guid.NewGuid(), Spec(Guid.NewGuid()));
        var stops = Stops(draft);
        var route = Route([.. stops.Select(stop => stop.Visit.Place.Location)]);
        var plan = TripSchedule.Build(1, stops, route, Start, draft.Input.LatestEnd, [], []);
        var planned = draft.WithPlan(plan, 1);
        Assert.Equal(ErrorCodes.TripDepartureNotReached,
            Assert.Throws<ContractFailure>(() => planned.Activate(Start.AddTicks(-1), 1)).Code);
        var trip = planned.Activate(Start, 1);
        Assert.Equal(TripState.Cancelled, draft.Cancel().State);
        Assert.Throws<ContractFailure>(() => draft.Snapshot());
        Assert.Throws<ContractFailure>(() => trip.Cancel());
        Assert.Throws<ContractFailure>(() => trip.Finish(Start));
        Assert.Throws<ContractFailure>(() => trip.Complete(stops[1].Id, null, null, Start));
        trip = trip.Complete(stops[0].Id, null, null, Start);
        Assert.Equal(2, trip.Plan!.Version);
        Assert.Equal(stops[0].Id, trip.Plan.Stops[0].Stop.Id);
        Assert.Throws<ContractFailure>(() => trip.Complete(stops[0].Id, null, null, Start));
        var early = trip.FinishEarly(Start.AddMinutes(1));
        Assert.Equal(TripState.Completed, early.State);
        Assert.Equal(Start.AddMinutes(1), early.CompletedAt);
        Assert.True(early.FinishedEarly);
        Assert.Same(trip.Plan, early.Plan);
        Assert.Same(trip.Base, early.Base);
        var end = Start.AddHours(1);
        var finished = trip.Complete(stops[1].Id, null, null, end).Finish(end);
        Assert.Equal(TripState.Completed, finished.State);
        Assert.Equal(end, finished.CompletedAt);
        Assert.False(finished.FinishedEarly);
    }

    internal static TripInput Spec(Guid vehicle, DateTimeOffset? at = null)
    {
        var start = at ?? Start;
        return new(vehicle, start, start.AddHours(3),
            [new(null, StopKind.Start, VisitAt(55, 37, start, start.AddHours(3), 0)),
             new(null, StopKind.End, VisitAt(56, 38, start, start.AddHours(3), 0))], []);
    }

    internal static Visit VisitAt(double lat, double lon, DateTimeOffset start, DateTimeOffset end, long service) =>
        new(new(new(lat, lon), "Synthetic stop", "Europe/Moscow"), new(start, end), service);

    internal static ImmutableArray<Stop> Stops(Trip trip) =>
        [.. trip.Input.Stops.Select(stop => new Stop(stop.Id!.Value, stop.Kind, StopState.Pending, null, null, stop.Visit, null))];

    internal static RouteResult Route(ImmutableArray<Point> points)
    {
        var lines = points.Zip(points.Skip(1)).Select(pair => ImmutableArray.Create(pair.First, pair.Second)).ToImmutableArray();
        return new(lines, [.. lines.Select(_ => new Leg(1000, 1200))], new(lines.Length * 1000, lines.Length * 1200),
            Territory.DomesticConfirmed, false, false, new(0, "RUB"), "synthetic-1", null, []);
    }
}
