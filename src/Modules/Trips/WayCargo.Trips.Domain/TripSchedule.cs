using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Trips.Domain;

public static class TripSchedule
{
    public static RoutePlanSnapshot Build(long version, ImmutableArray<Stop> stops, RouteResult route,
        DateTimeOffset start, DateTimeOffset latestEnd, ImmutableArray<Window> unavailable,
        ImmutableArray<LegCapacity> capacity)
    {
        if (route.Legs.IsDefault || route.Legs.Length != stops.Length - 1 || route.Total is null ||
            route.Total.DistanceMeters < 0 || route.Total.DrivingSeconds < 0 ||
            route.Legs.Any(leg => leg is null || leg.DrivingSeconds is < 0 or > 31_536_000 ||
                leg.DistanceMeters is < 0 or > 100_000_000) ||
            route.Lines.IsDefaultOrEmpty || route.Lines.Length != route.Legs.Length || route.Lines.Length > 50 ||
            route.Lines.Any(line => line.IsDefault || line.Length < 2 || line.Any(point => point is null)) ||
            route.Lines.Sum(line => (long)line.Length) > 250_000)
        {
            throw new ContractFailure(ErrorCodes.InvalidProviderResponse);
        }

        var timed = StopSchedule.Build(stops, route.Legs, start, latestEnd, unavailable);
        if (timed.IsEmpty) throw new ContractFailure(ErrorCodes.NoRoute);
        return new(version, timed, route, capacity, StopSchedule.Measure(timed, route, start));
    }

    public static decimal BodyVolume(VehicleSpecSnapshot vehicle) => vehicle.Interior is { } size
        ? (decimal)size.LengthMm * size.WidthMm * size.HeightMm / 1_000_000_000m : 0;
}
