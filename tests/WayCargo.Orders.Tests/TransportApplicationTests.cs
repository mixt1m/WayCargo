using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Orders.Tests;

public sealed class TransportApplicationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SubmittedApplicationOutlivesRecommendationAndPreservesSnapshot()
    {
        var pending = Pending();
        var orderId = Guid.NewGuid();
        var approved = TransportApplication.Finish(pending, ApplicationState.Approved, Now.AddMinutes(20), orderId: orderId);
        Assert.Equal(ApplicationState.Approved, approved.State);
        Assert.Same(pending.Submitted, approved.Submitted);
        Assert.Equal(Now.AddHours(2), approved.ExpiresAt);
        Assert.Equal(OrderState.Confirmed, Order.Confirm(orderId, approved, Now.AddMinutes(20)).State);
    }

    [Fact]
    public void ExpiredRecommendationCannotBeSubmitted()
    {
        var pending = Pending();
        var submitted = Assert.IsType<RecommendationSnapshot>(pending.Submitted);
        Assert.Equal(ErrorCodes.Expired, Assert.Throws<ContractFailure>(() => TransportApplication.Submit(
            submitted, pending.Eligibility, submitted.ValidUntil, TimeSpan.FromHours(2))).Code);
    }

    [Theory]
    [InlineData(ApplicationState.Approved)]
    [InlineData(ApplicationState.Rejected)]
    [InlineData(ApplicationState.Withdrawn)]
    [InlineData(ApplicationState.Invalidated)]
    public void ExpirationWinsAfterLockWait(ApplicationState requested)
    {
        var pending = Pending();
        var expired = TransportApplication.Finish(pending, requested, pending.ExpiresAt, "Reason", Guid.NewGuid());
        Assert.Equal(ApplicationState.Expired, expired.State);
        Assert.Null(expired.OrderId);
        Assert.Equal(ErrorCodes.Expired, expired.Reason);
        Assert.Throws<ContractFailure>(() => Order.Confirm(Guid.NewGuid(), expired, pending.ExpiresAt));
    }

    [Theory]
    [InlineData(ApplicationState.Approved)]
    [InlineData(ApplicationState.Rejected)]
    [InlineData(ApplicationState.Withdrawn)]
    [InlineData(ApplicationState.Expired)]
    [InlineData(ApplicationState.Invalidated)]
    public void TerminalStateIsImmutable(ApplicationState state)
    {
        Assert.Throws<ContractFailure>(() => TransportApplication.Finish(Pending() with { State = state },
            ApplicationState.Invalidated, Now, "Changed"));
    }

    [Fact]
    public void TransitionBeforeCreationIsRejected()
    {
        Assert.Throws<ContractFailure>(() => TransportApplication.Finish(Pending(),
            ApplicationState.Withdrawn, Now.AddTicks(-1)));
    }

    [Fact]
    public void CannotExpireEarlyOrApproveWithoutOrder()
    {
        Assert.Throws<ContractFailure>(() => TransportApplication.Finish(Pending(), ApplicationState.Expired, Now));
        Assert.Throws<ContractFailure>(() => TransportApplication.Finish(Pending(), ApplicationState.Approved, Now));
    }

    private static ApplicationRecord Pending()
    {
        var recommendation = new RecommendationSnapshot(Guid.NewGuid(), Guid.NewGuid(), Now.AddMinutes(15),
            new(1, 1, 1, "routing-v1", "packing-v1"),
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(1000m, "RUB"),
                new(Now, Now.AddHours(1)), new(Now.AddHours(1), Now.AddHours(3)), "terms"),
            new(2, [], new([], [], new(0, 0), Territory.Unknown, null, null, null, "routing-v1", null, []), []),
            new("packing-v1", "input", []), 0, 0, 0,
            new(new(0m, "RUB"), null, []), "plan", []);
        return TransportApplication.Submit(recommendation, new DocumentEligibility(Guid.NewGuid(), 1, Guid.NewGuid(), 1),
            Now, TimeSpan.FromHours(2));
    }
}
