using System.Collections.Immutable;
using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Contracts.V1;

public sealed record Inputs(long CargoVersion, long TripVersion, long VehicleVersion,
    string RoutingRevision, string PackingRevision);

public sealed record Economics(Money KnownExtraCosts, Money? ExtraProfit,
    ImmutableArray<string> MissingCosts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TripCosts? Details = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Money? AfterKnownCosts = null);

public sealed record TripTimeComparison(TripTime Baseline, TripTime Proposed)
{
    public TripTime Change => Proposed.ChangeFrom(Baseline);
}

public sealed record OfferTerms(Guid CargoId, Guid TripId, Guid VehicleId, Guid DriverId,
    Guid ShipperId, Money Price, Window Pickup, Window Delivery, string TermsHash);

public enum RecommendationSource { Automatic, Manual }

public sealed record FinishChange(Place Previous, Place Proposed);

public sealed record RecommendationSnapshot(Guid Id, Guid? JobId, DateTimeOffset ValidUntil,
    Inputs Inputs, OfferTerms Terms, RoutePlanSnapshot ProposedRoute, PackingPlan Packing,
    long AdditionalMeters, long AdditionalDrivingSeconds, long AdditionalTotalSeconds,
    Economics Economics, string PlanHash, ImmutableArray<string> Warnings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    RecommendationSource Source = RecommendationSource.Automatic,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FinishChange? FinishChange = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SearchIncomplete = false,
    TripTimeComparison? Time = null);

public interface IRecommendationReader
{
    Task<RecommendationSnapshot?> GetAsync(Guid recommendationId, Guid driverId, CancellationToken ct);
}

public interface IRecommendationRevalidator
{
    Task<RecommendationSnapshot> RecalculateAsync(RecommendationSnapshot submitted,
        CargoSnapshot cargo, TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct);
}
