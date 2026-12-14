using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.Trips.Contracts.V1;

public sealed record TripCosts(Money KnownTotal, decimal? Fuel, decimal? Operating, decimal? Driving,
    decimal? ServiceWait, decimal? Toll, ImmutableArray<string> MissingCosts)
{
    public const decimal MoneyLimit = 10_000_000_000_000_000m;

    public static TripCosts Calculate(CostProfile rates, long meters, decimal drivingSeconds, long totalSeconds,
        decimal? toll)
    {
        decimal km = meters / 1000m;
        decimal? fuel = rates.LitersPer100Km is null || rates.RubPerLiter is null ? null :
            km == 0 || rates.LitersPer100Km == 0 || rates.RubPerLiter == 0 ? 0 :
            km / 100 * rates.LitersPer100Km * rates.RubPerLiter;
        decimal? operating = km * rates.OperatingRubPerKm;
        decimal? driving = drivingSeconds * rates.DrivingRubPerHour / 3600;
        decimal? serviceWait = (totalSeconds - drivingSeconds) * rates.ServiceWaitRubPerHour / 3600;
        decimal known = 0;
        var missing = ImmutableArray.CreateBuilder<string>();
        Accumulate(fuel, "Fuel");
        Accumulate(operating, "Operating");
        Accumulate(driving, "Driving");
        Accumulate(serviceWait, "ServiceWait");
        Accumulate(toll, "Toll");
        known = Round(known);
        if (known is <= -MoneyLimit or >= MoneyLimit) throw new OverflowException();
        return new(new(known, "RUB"), RoundArticle(fuel), RoundArticle(operating), RoundArticle(driving),
            RoundArticle(serviceWait), RoundArticle(toll), missing.ToImmutable());

        void Accumulate(decimal? amount, string name)
        {
            if (amount.HasValue) known += amount.Value;
            else missing.Add(name);
        }
    }

    private static decimal Round(decimal amount) => decimal.Round(amount, 2, MidpointRounding.ToEven);

    private static decimal? RoundArticle(decimal? amount) => amount.HasValue ? Round(amount.Value) : null;
}
