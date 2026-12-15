using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Application;

public static class TripEconomics
{
    public static Economics Calculate(Money price, CostProfile costs, RouteResult baseline, RouteResult next,
        long totalSecondsDelta, long? drivingSecondsDelta = null)
    {
        var (details, balance) = CalculateCore(price, costs, baseline, next, totalSecondsDelta, drivingSecondsDelta);
        return new(details.KnownTotal, details.MissingCosts.IsEmpty ? balance : null,
            details.MissingCosts, details, details.MissingCosts.Length == 5 ||
                balance.Amount is <= -TripCosts.MoneyLimit or >= TripCosts.MoneyLimit ? null : balance);
    }

    public static PrimaryCargoEconomics CalculateTotal(Money price, CostProfile costs, RouteResult route, long totalSeconds)
    {
        var (details, balance) = CalculateCore(price, costs, null, route, totalSeconds, null);
        return new(details.KnownTotal, balance, details.MissingCosts.IsEmpty ? balance : null, details.MissingCosts, details);
    }

    internal static void Validate(CostProfile costs)
    {
        if (new[] { costs.LitersPer100Km, costs.RubPerLiter,
            costs.OperatingRubPerKm, costs.DrivingRubPerHour, costs.ServiceWaitRubPerHour }
            .Any(value => value is < 0 or > 999_999_999_999_999.99m ||
                value.HasValue && decimal.Round(value.Value, 2) != value))
            throw new ContractFailure(ErrorCodes.InvalidInput);
    }

    private static (TripCosts Details, Money Balance) CalculateCore(Money price, CostProfile costs, RouteResult? baseline,
        RouteResult next, long totalSeconds, long? drivingSeconds)
    {
        try
        {
            if (price.Currency != "RUB") throw new ContractFailure(ErrorCodes.InvalidInput);
            Validate(costs);
            long meters = checked(next.Total.DistanceMeters - (baseline?.Total.DistanceMeters ?? 0));
            decimal driving = drivingSeconds ?? ((decimal)next.Total.DrivingSeconds - (baseline?.Total.DrivingSeconds ?? 0));
            var details = TripCosts.Calculate(costs, meters, driving, totalSeconds,
                Toll(next) - (baseline is null ? 0 : Toll(baseline)));
            var balance = price.Amount - details.KnownTotal.Amount;
            if ((baseline is null || details.MissingCosts.IsEmpty) &&
                balance is <= -TripCosts.MoneyLimit or >= TripCosts.MoneyLimit)
                throw new ContractFailure(ErrorCodes.InvalidInput);
            return (details, new(balance, "RUB"));
        }
        catch (OverflowException) { throw new ContractFailure(ErrorCodes.InvalidInput); }
    }

    private static decimal? Toll(RouteResult route) => route.HasToll == false ? 0 :
        route.KnownTollCost is { Currency: "RUB" } toll ? toll.Amount : null;
}
