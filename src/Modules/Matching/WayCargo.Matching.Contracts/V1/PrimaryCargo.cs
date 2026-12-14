using System.Collections.Immutable;
using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Contracts.V1;

public sealed record PrimaryCargoRequest(Guid CargoId, Guid VehicleId, Place Origin,
    DateTimeOffset Departure, DateTimeOffset LatestEnd, ImmutableArray<Window> Unavailable,
    CostProfile? Costs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TripSearchSettings? SearchSettings = null);

public sealed record PrimaryCargoInputs(long CargoVersion, long VehicleVersion, long DriverVersion,
    Guid DriverDocumentId, long DriverDocumentVersion, Guid VehicleDocumentId, long VehicleDocumentVersion,
    string RoutingRevision, string PackingRevision);

public sealed record PrimaryCargoTerms(Guid CargoId, Guid VehicleId, Guid DriverId, Guid ShipperId,
    Money Price, Window Pickup, Window Delivery, string TermsHash);

public sealed record PrimaryCargoEconomics(Money KnownCosts, Money AfterKnownCosts, Money? Profit,
    ImmutableArray<string> MissingCosts);

public sealed record PrimaryCargoCalculation(Guid Id, DateTimeOffset ValidUntil, PrimaryCargoRequest Request,
    PrimaryCargoInputs Inputs, PrimaryCargoTerms Terms, RoutePlanSnapshot ProposedRoute, PackingPlan Packing,
    PrimaryCargoEconomics Economics, string PlanHash, ImmutableArray<string> Warnings);

public sealed record PrimaryCargoPlanHashInput(string Schema, PrimaryCargoInputs Inputs,
    RoutePlanSnapshot Plan, PackingPlan Packing);

public interface IPrimaryCargoCalculationReader
{
    Task<PrimaryCargoCalculation> GetCurrentAsync(Guid driverId, Guid calculationId, CancellationToken ct);
}

public interface IPrimaryCargoRevalidator
{
    // The caller supplies its trusted, persisted offer snapshot and enforces the offer deadline.
    Task<PrimaryCargoCalculation> RecalculateAsync(PrimaryCargoCalculation submitted, CancellationToken ct);
}
