using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Application;

public static class TripEconomics
{
    public static Economics Calculate(Money price, CostProfile costs, RouteResult baseline, RouteResult next,
        long totalSecondsDelta)
    {
        decimal km = (next.Total.DistanceMeters - baseline.Total.DistanceMeters) / 1000m;
        long driving = next.Total.DrivingSeconds - baseline.Total.DrivingSeconds;
        decimal known = 0;
        var missing = ImmutableArray.CreateBuilder<string>();
        Add(km * costs.LitersPer100Km * costs.RubPerLiter / 100, "Fuel");
        Add(km * costs.OperatingRubPerKm, "Operating");
        Add(driving * costs.DrivingRubPerHour / 3600, "Driving");
        Add((totalSecondsDelta - driving) * costs.ServiceWaitRubPerHour / 3600, "ServiceWait");
        Add(Toll(next) - Toll(baseline), "Toll");
        known = decimal.Round(known, 2, MidpointRounding.ToEven);
        return new(new(known, "RUB"), missing.Count == 0 ? new(price.Amount - known, "RUB") : null,
            missing.ToImmutable());

        void Add(decimal? amount, string name)
        {
            if (amount.HasValue) known += amount.Value;
            else missing.Add(name);
        }
    }

    private static decimal? Toll(RouteResult route) => route.HasToll == false ? 0 :
        route.KnownTollCost is { Currency: "RUB" } toll ? toll.Amount : null;
}