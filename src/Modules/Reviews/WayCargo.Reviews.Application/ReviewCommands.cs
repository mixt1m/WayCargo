using WayCargo.BuildingBlocks.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Reviews.Application;

public sealed record ReviewReceipt(Guid Id, Guid DriverId, long Version, DateTimeOffset CreatedAt);

public interface IReviewWriter
{
    Task<ReviewReceipt> CreateAsync(OrderAccessSnapshot order, int rating, string? comment, CancellationToken ct);
}

public sealed class ReviewCommands(IIdempotentExecution commands, IActorReader actors,
    IOrderReadService orders, IReviewWriter reviews)
{
    public Task<ReviewReceipt> CreateAsync(Guid orderId, int rating, string? comment, IdempotentRequest request,
        CancellationToken ct)
    {
        ReviewRules.Validate(rating, comment);
        return commands.RunAsync(request, async token =>
        {
            if (await actors.GetAsync(request.ActorId, ReadMode.ForUpdate, token) is not { Enabled: true, EmailConfirmed: true } user ||
                !user.Roles.Contains(BusinessRole.Shipper))
                throw new ContractFailure(ErrorCodes.Forbidden);
        }, async token =>
        {
            var order = ReviewRules.RequireEligible(await orders.GetAsync(orderId, ReadMode.ForUpdate, token), request.ActorId);
            return await reviews.CreateAsync(order, rating, comment, token);
        }, ct);
    }
}
