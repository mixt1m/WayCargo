using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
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
        try { return CalculateCore(price, costs, baseline, next, totalSecondsDelta); }
        catch (OverflowException) { throw new ContractFailure(ErrorCodes.InvalidInput); }
    }

    private static Economics CalculateCore(Money price, CostProfile costs, RouteResult baseline, RouteResult next,
        long totalSecondsDelta)
    {
        if (price.Currency != "RUB" || new[] { costs.LitersPer100Km, costs.RubPerLiter,
            costs.OperatingRubPerKm, costs.DrivingRubPerHour, costs.ServiceWaitRubPerHour }
            .Any(value => value is < 0 or > 999_999_999_999_999.99m ||
                value.HasValue && decimal.Round(value.Value, 2) != value))
            throw new ContractFailure(ErrorCodes.InvalidInput);
        decimal km = ((decimal)next.Total.DistanceMeters - baseline.Total.DistanceMeters) / 1000m;
        decimal driving = (decimal)next.Total.DrivingSeconds - baseline.Total.DrivingSeconds;
        decimal known = 0;
        var missing = ImmutableArray.CreateBuilder<string>();
        Add(costs.LitersPer100Km is null || costs.RubPerLiter is null ? null :
            km == 0 || costs.LitersPer100Km == 0 || costs.RubPerLiter == 0 ? 0 :
            km / 100 * costs.LitersPer100Km * costs.RubPerLiter, "Fuel");
        Add(km * costs.OperatingRubPerKm, "Operating");
        Add(driving * costs.DrivingRubPerHour / 3600, "Driving");
        Add((totalSecondsDelta - driving) * costs.ServiceWaitRubPerHour / 3600, "ServiceWait");
        Add(Toll(next) - Toll(baseline), "Toll");
        known = decimal.Round(known, 2, MidpointRounding.ToEven);
        decimal? profit = missing.Count == 0 ? price.Amount - known : null;
        if (Math.Abs(known) >= 10_000_000_000_000_000m || profit is <= -10_000_000_000_000_000m or >= 10_000_000_000_000_000m)
            throw new ContractFailure(ErrorCodes.InvalidInput);
        return new(new(known, "RUB"), profit.HasValue ? new(profit.Value, "RUB") : null,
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