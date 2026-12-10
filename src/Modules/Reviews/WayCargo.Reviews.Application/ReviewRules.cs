using WayCargo.BuildingBlocks.Application;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Reviews.Application;

public static class ReviewRules
{
    public static OrderAccessSnapshot RequireEligible(OrderAccessSnapshot? order, Guid shipper)
    {
        if (order is null || order.ShipperId != shipper) throw new ContractFailure(ErrorCodes.NotFound);
        if (order.State != OrderState.Closed) throw new ContractFailure(ErrorCodes.StateConflict);
        return order;
    }

    public static void Validate(int rating, string? comment)
    {
        if (rating is < 1 or > 5 || comment is { Length: > 2000 } || comment?.Contains('\0') == true)
            throw new ContractFailure(ErrorCodes.InvalidInput);
    }
}
