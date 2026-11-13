using Microsoft.Extensions.DependencyInjection;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Packing.Application;
using WayCargo.Trips.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Tests;

public sealed partial class PostgresTripsTests
{
    [TripsPostgresTheory]
    [InlineData(-1220)]
    [InlineData(0)]
    [InlineData(120)]
    public async Task MatchingProposalPassesTripsAssignmentBeforeAndAfterLoading(int pickupOffsetSeconds)
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var ports = services.GetRequiredService<TestPorts>();
        var store = services.GetRequiredService<ITripStore>();
        var transaction = services.GetRequiredService<ITripsCommandScope>();
        var assignments = services.GetRequiredService<ITripPlanPort>();
        var reader = services.GetRequiredService<ITripSnapshotReader>();
        var spec = TripTests.Spec(ports.Vehicle) with { FrozenHorizonSeconds = 0 };
        var draft = Trip.Create(ports.Driver, spec);
        var planner = services.GetRequiredService<TripPlanner>();
        var route = await planner.BuildAsync(draft, ports.Spec, TripTests.Stops(draft), default);
        var planned = draft.WithPlan(route with { Capacity = TripPlanner.Capacity(route, ports.Spec, []) }, 1);
        await transaction.ExecuteAsync(async ct => { await store.SaveAsync(planned, null, ct); return planned; }, default);
        var search = new InsertionSearch(ports, new ExtremePointsStrategy(), new LoadPlanVerifier(),
            new AssignmentFingerprint(), TimeProvider.System, new());

        var firstCargo = Cargo();
        var firstOrder = Guid.CreateVersion7();
        var first = await Assign(firstCargo, firstOrder);
        var pickup = first.ProposedRoute.Stops[1].Stop;
        var active = await transaction.ExecuteAsync(async ct =>
        {
            var current = (await store.GetAsync(planned.Id, ReadMode.ForUpdate, ct))!;
            var next = current.Activate(spec.Departure, 1).Complete(route.Stops[0].Stop.Id, null, null, spec.Departure)
                .Complete(pickup.Id, firstOrder, StopKind.Pickup, first.ProposedRoute.Stops[1].Departure.AddSeconds(pickupOffsetSeconds));
            await store.SaveAsync(next, current.Version, ct);
            return next;
        }, default);
        var nextCargo = Cargo();
        var second = await Assign(nextCargo, Guid.CreateVersion7());
        Assert.Equal(active.Plan!.Stops.Take(2), second.ProposedRoute.Stops.Take(2));
        Assert.Equal(active.Base!.Location, second.ProposedRoute.Route.Lines[1][0]);
        Assert.Equal(firstCargo.Id, second.ProposedRoute.Stops[2].Stop.CargoId);
        Assert.Equal(nextCargo.Id, second.ProposedRoute.Stops[3].Stop.CargoId);
        var persisted = (await reader.GetAsync(planned.Id, ReadMode.Snapshot, default))!;
        Assert.Equal(2, persisted.Commitments.Length);
        Assert.Equal(active.Onboard.ToArray(), persisted.Onboard.ToArray());
        Assert.Equal(second.PlanHash, WireJson.Sha256(PlanHashInput.Create(second.Inputs, persisted.CurrentRoute,
            persisted.CurrentPacking!, [.. persisted.CurrentRoute.Stops.Where(s => s.Stop.CargoId == nextCargo.Id).Select(s => s.Stop.Id)])));

        ports.VehicleVersion = 2;
        Assert.Equal(ErrorCodes.StaleVersion, (await Assert.ThrowsAsync<ContractFailure>(
            () => reader.GetAsync(planned.Id, ReadMode.Snapshot, default))).Code);
        ports.VehicleVersion = 1;

        async Task<RecommendationSnapshot> Assign(CargoSnapshot cargo, Guid order)
        {
            var snapshot = (await reader.GetAsync(planned.Id, ReadMode.Snapshot, default))!;
            var result = await search.ComputeAsync(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(),
                Guid.CreateVersion7(), cargo, snapshot, ports.Spec, default);
            await transaction.ExecuteAsync(async ct =>
            {
                await assignments.ApplyAssignmentAsync(new(planned.Id, snapshot.Version, order, cargo.Id, 1,
                    result.ProposedRoute, result.Packing, result.PlanHash), cargo, ct);
                return planned;
            }, default);
            return result;
        }

        CargoSnapshot Cargo() => new(Guid.CreateVersion7(), 1, ports.Shipper, CargoState.Published,
            TripTests.VisitAt(55.2, 37.2, spec.Departure, spec.LatestEnd, 30),
            TripTests.VisitAt(55.4, 37.4, spec.Departure, spec.LatestEnd, 30),
            [new(Guid.CreateVersion7(), "Cuboid", new(1000, 1000, 1000), 1000, 1, [Orientation.XYZ], false, null, true, null, [], [], true)],
            1000, 1, new(18000, "RUB"), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class AssignmentFingerprint : IMatchingFingerprint
    {
        public string Sha256<T>(T value) => WireJson.Sha256(value);
    }
}