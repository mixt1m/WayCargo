using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Orders.Domain;

public sealed record ApplicationTerms(Guid CargoId, Guid VehicleId, Guid DriverId, Guid ShipperId,
    Money Price, Window Pickup, Window Delivery);

public sealed record ApplicationRecord(Guid Id, long Version, ApplicationState State,
    RecommendationSnapshot? Submitted, DocumentEligibility Eligibility, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt, Guid? OrderId = null, string? Reason = null,
    PrimaryCargoCalculation? Primary = null, Guid? CreatedTripId = null)
{
    public Guid? TripId => Submitted?.Terms.TripId ?? CreatedTripId;
    public long CargoVersion => Submitted?.Inputs.CargoVersion ?? Primary!.Inputs.CargoVersion;
    public ApplicationTerms Terms => Primary is { Terms: var primary }
        ? new(primary.CargoId, primary.VehicleId, primary.DriverId, primary.ShipperId,
            primary.Price, primary.Pickup, primary.Delivery)
        : new(Submitted!.Terms.CargoId, Submitted.Terms.VehicleId, Submitted.Terms.DriverId, Submitted.Terms.ShipperId,
            Submitted.Terms.Price, Submitted.Terms.Pickup, Submitted.Terms.Delivery);
}

public static class TransportApplication
{
    public static ApplicationRecord Submit(RecommendationSnapshot recommendation, DocumentEligibility eligibility,
        DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(recommendation);
        ArgumentNullException.ThrowIfNull(eligibility);
        ValidateSubmission(recommendation.Id, recommendation.ValidUntil, now, lifetime);
        return new(Guid.CreateVersion7(), 1, ApplicationState.Pending, recommendation, eligibility,
            now.ToUniversalTime(), (now + lifetime).ToUniversalTime());
    }

    public static ApplicationRecord Submit(PrimaryCargoCalculation calculation, DocumentEligibility eligibility,
        DateTimeOffset now, TimeSpan lifetime, DateTimeOffset publicationDeadline)
    {
        ArgumentNullException.ThrowIfNull(calculation);
        ArgumentNullException.ThrowIfNull(eligibility);
        ValidateSubmission(calculation.Id, calculation.ValidUntil, now, lifetime);
        if (publicationDeadline <= now) throw new ContractFailure(ErrorCodes.Expired, calculation.Id);
        var deadline = now + lifetime;
        return new(Guid.CreateVersion7(), 1, ApplicationState.Pending, null, eligibility,
            now.ToUniversalTime(), (deadline < publicationDeadline ? deadline : publicationDeadline).ToUniversalTime(),
            Primary: calculation);
    }

    private static void ValidateSubmission(Guid id, DateTimeOffset validUntil, DateTimeOffset now, TimeSpan lifetime)
    {
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromDays(30))
            throw new ContractFailure(ErrorCodes.InvalidInput);
        if (validUntil <= now) throw new ContractFailure(ErrorCodes.Expired, id);
    }

    public static ApplicationRecord Finish(ApplicationRecord current, ApplicationState target,
        DateTimeOffset now, string? reason = null, Guid? orderId = null, Guid? createdTripId = null)
    {
        if (now < current.CreatedAt || current.State != ApplicationState.Pending ||
            target == ApplicationState.Pending || !Enum.IsDefined(target))
            throw new ContractFailure(ErrorCodes.StateConflict, current.Id);
        // Expiration wins over any requested terminal transition after the database deadline.
        if (now >= current.ExpiresAt)
        {
            target = ApplicationState.Expired;
            reason = ErrorCodes.Expired;
            orderId = null;
            createdTripId = null;
        }
        else if (target == ApplicationState.Expired)
            throw new ContractFailure(ErrorCodes.StateConflict, current.Id);
        if (target == ApplicationState.Approved && (orderId is null || orderId == Guid.Empty))
            throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        if (target != ApplicationState.Approved && orderId is not null)
            throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        if (target == ApplicationState.Approved && current.Primary is not null
            ? createdTripId is null || createdTripId == Guid.Empty
            : createdTripId is not null)
            throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        if (target is ApplicationState.Invalidated or ApplicationState.Rejected && string.IsNullOrWhiteSpace(reason))
            throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        if (reason?.Length > 1000) throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        return current with
        {
            Version = checked(current.Version + 1), State = target, Reason = reason, OrderId = orderId,
            CreatedTripId = createdTripId
        };
    }
}
