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
        var (known, balance, missing) = CalculateCore(price, costs, baseline, next, totalSecondsDelta);
        return new(known, balance, missing);
    }

    public static PrimaryCargoEconomics CalculateTotal(Money price, CostProfile costs, RouteResult route, long totalSeconds)
    {
        var (known, balance, missing) = CalculateCore(price, costs, null, route, totalSeconds);
        return new(known, balance!, missing.IsEmpty ? balance : null, missing);
    }

    internal static void Validate(CostProfile costs)
    {
        if (new[] { costs.LitersPer100Km, costs.RubPerLiter,
            costs.OperatingRubPerKm, costs.DrivingRubPerHour, costs.ServiceWaitRubPerHour }
            .Any(value => value is < 0 or > 999_999_999_999_999.99m ||
                value.HasValue && decimal.Round(value.Value, 2) != value))
            throw new ContractFailure(ErrorCodes.InvalidInput);
    }

    private static (Money Known, Money? Balance, ImmutableArray<string> Missing) CalculateCore(Money price, CostProfile costs, RouteResult? baseline,
        RouteResult next, long totalSeconds)
    {
        try { return Sum(price, costs, baseline, next, totalSeconds); }
        catch (OverflowException) { throw new ContractFailure(ErrorCodes.InvalidInput); }
    }

    private static (Money Known, Money? Balance, ImmutableArray<string> Missing) Sum(Money price, CostProfile costs, RouteResult? baseline, RouteResult next,
        long totalSeconds)
    {
        if (price.Currency != "RUB") throw new ContractFailure(ErrorCodes.InvalidInput);
        Validate(costs);
        decimal km = ((decimal)next.Total.DistanceMeters - (baseline?.Total.DistanceMeters ?? 0)) / 1000m;
        decimal driving = (decimal)next.Total.DrivingSeconds - (baseline?.Total.DrivingSeconds ?? 0);
        decimal known = 0;
        var missing = ImmutableArray.CreateBuilder<string>();
        Add(costs.LitersPer100Km is null || costs.RubPerLiter is null ? null :
            km == 0 || costs.LitersPer100Km == 0 || costs.RubPerLiter == 0 ? 0 :
            km / 100 * costs.LitersPer100Km * costs.RubPerLiter, "Fuel");
        Add(km * costs.OperatingRubPerKm, "Operating");
        Add(driving * costs.DrivingRubPerHour / 3600, "Driving");
        Add((totalSeconds - driving) * costs.ServiceWaitRubPerHour / 3600, "ServiceWait");
        Add(Toll(next) - (baseline is null ? 0 : Toll(baseline)), "Toll");
        known = decimal.Round(known, 2, MidpointRounding.ToEven);
        var balance = missing.Count == 0 || baseline is null ? price.Amount - known : (decimal?)null;
        if (Math.Abs(known) >= 10_000_000_000_000_000m || balance is <= -10_000_000_000_000_000m or >= 10_000_000_000_000_000m)
            throw new ContractFailure(ErrorCodes.InvalidInput);
        return (new(known, "RUB"), balance.HasValue ? new(balance.Value, "RUB") : null, missing.ToImmutable());

        void Add(decimal? amount, string name)
        {
            if (amount.HasValue) known += amount.Value;
            else missing.Add(name);
        }
    }

    private static decimal? Toll(RouteResult route) => route.HasToll == false ? 0 :
        route.KnownTollCost is { Currency: "RUB" } toll ? toll.Amount : null;
}
