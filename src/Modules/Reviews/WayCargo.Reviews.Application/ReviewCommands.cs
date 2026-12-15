using WayCargo.BuildingBlocks.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Reviews.Contracts.V1;

namespace WayCargo.Reviews.Application;

public sealed record ReviewReceipt(Guid Id, Guid DriverId, long Version, DateTimeOffset CreatedAt)
{
    // Legacy idempotency receipts were always for reviews of the driver.
    public Guid RecipientId { get; init; } = DriverId;
    public ReviewRecipientRole RecipientRole { get; init; } = ReviewRecipientRole.Driver;
}

public interface IReviewWriter
{
    Task<ReviewReceipt> CreateAsync(Guid orderId, ReviewParties parties, int rating, string? comment,
        CancellationToken ct);
}

public sealed class ReviewCommands(IIdempotentExecution commands, IActorReader actors,
    IOrderReadService orders, IReviewWriter reviews)
{
    public Task<ReviewReceipt> CreateAsync(Guid orderId, int rating, string? comment, IdempotentRequest request,
        CancellationToken ct)
    {
        ReviewRules.Validate(rating, comment);
        ReviewParties parties = null!;
        return commands.RunAsync(request, async token =>
        {
            if (await actors.GetAsync(request.ActorId, ReadMode.ForUpdate, token) is not { Enabled: true, EmailConfirmed: true } user)
                throw new ContractFailure(ErrorCodes.Forbidden);
            // Closed is terminal. A snapshot avoids locking the shared order for writes in opposite directions.
            var order = await orders.GetAsync(orderId, ReadMode.Snapshot, token);
            parties = ReviewRules.Resolve(order, user);
            if (order!.State != OrderState.Closed) throw new ContractFailure(ErrorCodes.StateConflict);
        }, token => reviews.CreateAsync(orderId, parties, rating, comment, token), ct);
    }
}
