using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Orders.Domain;

public sealed record ApplicationRecord(Guid Id, long Version, ApplicationState State,
    RecommendationSnapshot Submitted, DocumentEligibility Eligibility, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt, Guid? OrderId = null, string? Reason = null);

public static class TransportApplication
{
    public static ApplicationRecord Submit(RecommendationSnapshot recommendation, DocumentEligibility eligibility,
        DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(recommendation);
        ArgumentNullException.ThrowIfNull(eligibility);
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromDays(30))
            throw new ContractFailure(ErrorCodes.InvalidInput);
        if (recommendation.ValidUntil <= now) throw new ContractFailure(ErrorCodes.Expired, recommendation.Id);
        return new(Guid.CreateVersion7(), 1, ApplicationState.Pending, recommendation, eligibility,
            now.ToUniversalTime(), (now + lifetime).ToUniversalTime());
    }

    public static ApplicationRecord Finish(ApplicationRecord current, ApplicationState target,
        DateTimeOffset now, string? reason = null, Guid? orderId = null)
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
        }
        else if (target == ApplicationState.Expired)
            throw new ContractFailure(ErrorCodes.StateConflict, current.Id);
        if (target == ApplicationState.Approved && (orderId is null || orderId == Guid.Empty))
            throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        if (target != ApplicationState.Approved && orderId is not null)
            throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        if (target is ApplicationState.Invalidated or ApplicationState.Rejected && string.IsNullOrWhiteSpace(reason))
            throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        if (reason?.Length > 1000) throw new ContractFailure(ErrorCodes.InvalidInput, current.Id);
        return current with { Version = checked(current.Version + 1), State = target, Reason = reason, OrderId = orderId };
    }
}
