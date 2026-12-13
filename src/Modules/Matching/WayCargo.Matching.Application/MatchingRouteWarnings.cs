using System.Collections.Immutable;

using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Matching.Application;

internal static class MatchingRouteWarnings
{
    public static ImmutableArray<string> From(RouteResult route)
    {
        var warnings = route.Warnings.AsEnumerable();
        if (route.Territory == Territory.Unknown) warnings = warnings.Append("TerritoryUnknown");
        if (route.HasFerry != false) warnings = warnings.Append(route.HasFerry == true ? "Ferry" : "FerryUnknown");
        return [.. warnings.Distinct().Order(StringComparer.Ordinal)];
    }
}
