using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.DemoData;

// Synthetic routes for demo data only. They need no provider key and never reach the API or Worker images.
internal sealed class StraightLineRoutes : IRoutingProvider
{
    private const double DetourFactor = 1.15;
    private const double MetersPerSecond = 19;

    public Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct)
    {
        var pairs = request.Stops.Zip(request.Stops.Skip(1)).ToArray();
        var legs = pairs.Select(pair => Measure(pair.First, pair.Second)).ToImmutableArray();
        return Task.FromResult(new RouteResult(
            [.. pairs.Select(pair => ImmutableArray.Create(pair.First, pair.Second))], legs,
            new(legs.Sum(leg => leg.DistanceMeters), legs.Sum(leg => leg.DrivingSeconds)),
            Territory.DomesticConfirmed, HasFerry: false, HasToll: false, KnownTollCost: null,
            "demo-straight-line/1", Dataset: null, ["TruckLengthAndWidthNotVerified"]));
    }

    public Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest request, CancellationToken ct) =>
        Task.FromResult<ImmutableArray<Cell>>([.. request.Sources.SelectMany((source, row) =>
            request.Targets.Select((target, column) => new Cell(row, column, Measure(source, target))))]);

    private static Leg Measure(Point from, Point to)
    {
        const double radians = Math.PI / 180;
        double x = (to.Longitude - from.Longitude) * radians * Math.Cos((from.Latitude + to.Latitude) * radians / 2);
        double y = (to.Latitude - from.Latitude) * radians;
        double meters = Math.Sqrt(x * x + y * y) * 6_371_000 * DetourFactor;
        return new((long)meters, (long)(meters / MetersPerSecond));
    }
}
