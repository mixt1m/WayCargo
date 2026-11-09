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

        var result = ImmutableArray.CreateBuilder<TimedStop>(stops.Length);
        var departure = start;
        try
        {
            for (int i = 0; i < stops.Length; i++)
            {
                var stop = stops[i];
                var arrival = i == 0 ? start : SlotEnd(departure, route.Legs[i - 1].DrivingSeconds, unavailable);
                var service = arrival > stop.Visit.Window.Start ? arrival : stop.Visit.Window.Start;
                departure = SlotEnd(service, stop.Visit.ServiceSeconds, stop.Kind == StopKind.Break ? [] : unavailable);
                if (departure > stop.Visit.Window.End || departure > latestEnd)
                {
                    throw new ContractFailure(ErrorCodes.NoRoute);
                }

                result.Add(new(stop, arrival, departure));
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ContractFailure(ErrorCodes.NoRoute);
        }

        return new(version, result.MoveToImmutable(), route, capacity);
    }

    public static decimal BodyVolume(VehicleSpecSnapshot vehicle) => vehicle.Interior is { } size
        ? (decimal)size.LengthMm * size.WidthMm * size.HeightMm / 1_000_000_000m : 0;

    private static DateTimeOffset SlotEnd(DateTimeOffset start, long seconds, ImmutableArray<Window> unavailable)
    {
        var duration = TimeSpan.FromSeconds(seconds);
        var end = start + duration;
        if (seconds == 0)
        {
            return end;
        }

        foreach (var window in unavailable)
        {
            if (start < window.End && end > window.Start)
            {
                start = window.End;
                end = start + duration;
            }
        }

        return end;
    }
}
