using WayCargo.BuildingBlocks.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Reviews.Contracts.V1;

namespace WayCargo.Reviews.Application;

public sealed record ReviewParties(Guid AuthorId, Guid RecipientId, ReviewRecipientRole RecipientRole);

public static class ReviewRules
{
    public static ReviewParties Resolve(OrderAccessSnapshot? order, ActorSnapshot actor)
    {
        if (order is null || actor.Id != order.ShipperId && actor.Id != order.DriverId)
            throw new ContractFailure(ErrorCodes.NotFound);
        if (order.ShipperId == order.DriverId) throw new ContractFailure(ErrorCodes.StateConflict);

        if (actor.Id == order.ShipperId && actor.Roles.Contains(BusinessRole.Shipper))
            return new(actor.Id, order.DriverId, ReviewRecipientRole.Driver);
        if (actor.Id == order.DriverId && actor.Roles.Contains(BusinessRole.Driver))
            return new(actor.Id, order.ShipperId, ReviewRecipientRole.Shipper);
        throw new ContractFailure(ErrorCodes.Forbidden);
    }

    public static void Validate(int rating, string? comment)
    {
        if (rating is < 1 or > 5 || comment is { Length: > 2000 } || comment?.Contains('\0') == true)
            throw new ContractFailure(ErrorCodes.InvalidInput);
    }
}
