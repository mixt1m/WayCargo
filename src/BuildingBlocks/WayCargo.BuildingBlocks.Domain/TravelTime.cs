using System.Collections.Immutable;

namespace WayCargo.BuildingBlocks.Domain;

public static class TravelTime
{
    public static DateTimeOffset SlotEnd(DateTimeOffset start, long seconds, ImmutableArray<Window> unavailable) =>
        Slot(start, seconds, unavailable).End;

    public static (DateTimeOffset Start, DateTimeOffset End) Slot(
        DateTimeOffset start, long seconds, ImmutableArray<Window> unavailable)
    {
        var duration = TimeSpan.FromSeconds(seconds);
        var end = start + duration;
        if (seconds == 0) return (start, end);
        foreach (var window in unavailable)
        {
            if (start < window.End && end > window.Start)
            {
                start = window.End;
                end = start + duration;
            }
        }

        return (start, end);
    }
}
