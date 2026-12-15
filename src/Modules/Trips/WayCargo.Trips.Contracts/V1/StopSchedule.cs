using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Trips.Contracts.V1;

public static class StopSchedule
{
    public static ImmutableArray<TimedStop> Build(ImmutableArray<Stop> stops, ImmutableArray<Leg> legs,
        DateTimeOffset start, DateTimeOffset latestEnd, ImmutableArray<Window> unavailable, bool includeTiming = true)
    {
        if (legs.Length != stops.Length - 1) throw new ContractFailure(ErrorCodes.InvalidProviderResponse);
        var result = ImmutableArray.CreateBuilder<TimedStop>(stops.Length);
        var departure = start;
        try
        {
            for (int i = 0; i < stops.Length; i++)
            {
                var stop = stops[i];
                var arrival = i == 0 ? start : TravelTime.SlotEnd(departure, legs[i - 1].DrivingSeconds, unavailable);
                var windowStart = arrival > stop.Visit.Window.Start ? arrival : stop.Visit.Window.Start;
                var slot = TravelTime.Slot(windowStart, stop.Visit.ServiceSeconds, stop.Kind == StopKind.Break ? [] : unavailable);
                departure = slot.End;
                if (departure > stop.Visit.Window.End || departure > latestEnd) return [];

                // Use a single origin for elapsed seconds so fractional timestamps cannot lose a second at each boundary.
                StopTiming? timing = includeTiming ? new(slot.Start, slot.End,
                    Seconds(start, windowStart) - Seconds(start, arrival),
                    Seconds(start, slot.Start) - Seconds(start, windowStart), stop.Visit.ServiceSeconds) : null;
                result.Add(new(stop, arrival, departure, timing));
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            return [];
        }
        return result.MoveToImmutable();
    }

    public static PlanMetrics Measure(ImmutableArray<TimedStop> stops, RouteResult route,
        DateTimeOffset start, bool isRemaining = false)
    {
        long driving = route.Legs.Sum(leg => leg.DrivingSeconds);
        long waiting = stops.Sum(stop => stop.Timing!.WaitingSeconds);
        long service = stops.Where(stop => stop.Stop.Kind != StopKind.Break).Sum(stop => stop.Timing!.ServiceSeconds);
        long other = Seconds(start, stops[^1].Departure) - driving - waiting - service;
        Money? toll = route.HasToll == false ? new(0, "RUB") :
            route.KnownTollCost is { Currency: "RUB" } value ? value : null;
        return new(start, isRemaining, route.Total.DistanceMeters, new(driving, waiting, service, other), toll);
    }

    private static long Seconds(DateTimeOffset from, DateTimeOffset until) => (until - from).Ticks / TimeSpan.TicksPerSecond;
}
