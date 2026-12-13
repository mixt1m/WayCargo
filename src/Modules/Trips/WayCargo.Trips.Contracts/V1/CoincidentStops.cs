using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Trips.Contracts.V1;

public static class CoincidentStops
{
    public static async Task<RouteResult> RouteLogicalStopsAsync(this IRoutingProvider routing, RouteRequest request,
        CancellationToken ct)
    {
        var points = request.Stops;
        var roadStops = points.Where((point, index) => index == 0 || point != points[index - 1]).ToImmutableArray();
        if (roadStops.Length == points.Length) return await routing.RouteAsync(request, ct);

        var road = roadStops.Length == 1
            ? new RouteResult([], [], new(0, 0), Territory.Unknown, false, false, null, "stationary-v1", null, [])
            : await routing.RouteAsync(request with { Stops = roadStops }, ct);
        if (road.Legs.IsDefault || road.Lines.IsDefault || road.Legs.Length != roadStops.Length - 1 ||
            road.Lines.Length != road.Legs.Length)
            throw new ContractFailure(ErrorCodes.InvalidProviderResponse);

        var legs = ImmutableArray.CreateBuilder<Leg>(points.Length - 1);
        var lines = ImmutableArray.CreateBuilder<ImmutableArray<Point>>(points.Length - 1);
        for (int i = 1, roadIndex = 0; i < points.Length; i++)
        {
            if (points[i] == points[i - 1])
            {
                legs.Add(new(0, 0));
                lines.Add([points[i], points[i]]);
            }
            else
            {
                legs.Add(road.Legs[roadIndex]);
                lines.Add(road.Lines[roadIndex++]);
            }
        }
        return road with { Legs = legs.MoveToImmutable(), Lines = lines.MoveToImmutable() };
    }
}
