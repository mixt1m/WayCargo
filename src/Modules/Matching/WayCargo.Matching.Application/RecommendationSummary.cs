using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Application;

public sealed record RecommendationSummary(Guid Id, Guid CargoId, DateTimeOffset ValidUntil, Money Revenue,
    Economics Economics, long AdditionalMeters, long DrivingSeconds, long TotalSeconds, decimal MinimumKg,
    decimal MinimumM3, ImmutableArray<string> Warnings, TripTime? TimeChange = null)
{
    public static RecommendationSummary From(RecommendationSnapshot r) => new(r.Id, r.Terms.CargoId, r.ValidUntil,
        r.Terms.Price, r.Economics, r.AdditionalMeters, r.AdditionalDrivingSeconds, r.AdditionalTotalSeconds,
        r.ProposedRoute.Capacity.Min(c => c.RemainingKg), r.ProposedRoute.Capacity.Min(c => c.RemainingM3), r.Warnings,
        r.Time?.Change);
}
