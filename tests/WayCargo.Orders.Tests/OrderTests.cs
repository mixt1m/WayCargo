using WayCargo.BuildingBlocks.Application;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;

namespace WayCargo.Orders.Tests;

public sealed class OrderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DeliveryRequiresEvidenceAndPreservesItUntilClosed()
    {
        var confirmed = Confirmed();
        var loaded = Order.Move(confirmed, OrderState.Loaded, Now.AddMinutes(1));
        var moving = Order.Move(loaded, OrderState.InTransit, Now.AddMinutes(2));
        Assert.Throws<ContractFailure>(() => Order.Move(moving, OrderState.Delivered, Now.AddMinutes(3)));
        var evidence = Guid.NewGuid();
        var delivered = Order.Move(moving, OrderState.Delivered, Now.AddMinutes(3), evidenceId: evidence);
        var closed = Order.Move(delivered, OrderState.Closed, Now.AddMinutes(4));
        Assert.Equal(evidence, closed.EvidenceId);
        Assert.Equal(delivered.DeliveredAt, closed.DeliveredAt);
        Assert.Equal(Now.AddMinutes(4), closed.EndedAt);
        Assert.Equal(5, closed.Version);
        Assert.Equal(OrderState.Confirmed, confirmed.State);
    }

    [Theory]
    [InlineData(OrderState.Loaded)]
    [InlineData(OrderState.InTransit)]
    [InlineData(OrderState.Delivered)]
    [InlineData(OrderState.Closed)]
    [InlineData(OrderState.Cancelled)]
    public void CancellationIsForbiddenAfterConfirmed(OrderState state)
    {
        Assert.Throws<ContractFailure>(() => Order.Move(Confirmed() with { State = state },
            OrderState.Cancelled, Now, "Changed plans"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void CancellationRequiresReason(string? reason)
    {
        Assert.Throws<ContractFailure>(() => Order.Move(Confirmed(), OrderState.Cancelled, Now, reason));
    }

    [Fact]
    public void AutomaticCloseHonorsExactDeadlineAndOpenDispute()
    {
        var delivered = Confirmed() with { State = OrderState.Delivered, DeliveredAt = Now };
        Assert.Throws<ContractFailure>(() => Order.Move(delivered, OrderState.Closed,
            Now.AddHours(72).AddTicks(-1), automatic: true));
        Assert.Equal(OrderState.Closed, Order.Move(delivered, OrderState.Closed, Now.AddHours(72), automatic: true).State);
        var disputed = Order.SetDispute(delivered, delivered.Version, true, Now);
        Assert.Throws<ContractFailure>(() => Order.Move(disputed, OrderState.Closed, Now.AddHours(73), automatic: true));
        Assert.Throws<ContractFailure>(() => Order.Move(disputed, OrderState.Closed, Now.AddHours(73)));
        var resolved = Order.SetDispute(disputed, disputed.Version, false, Now.AddHours(73));
        Assert.Equal(OrderState.Closed, Order.Move(resolved, OrderState.Closed, Now.AddHours(73), automatic: true).State);
    }

    [Fact]
    public void DisputeCannotUseStaleVersionOrReopenClosedOrder()
    {
        var current = Confirmed();
        Assert.Equal(ErrorCodes.StaleVersion,
            Assert.Throws<ContractFailure>(() => Order.SetDispute(current, 2, true, Now)).Code);
        Assert.Throws<ContractFailure>(() => Order.SetDispute(current with { State = OrderState.Closed }, 1, true, Now));
    }

    [Fact]
    public void DuplicateLoadingAndBackwardTimeAreRejected()
    {
        var loaded = Order.Move(Confirmed(), OrderState.Loaded, Now);
        Assert.Throws<ContractFailure>(() => Order.Move(loaded, OrderState.Loaded, Now));
        Assert.Throws<ContractFailure>(() => Order.Move(loaded, OrderState.InTransit, Now.AddTicks(-1)));
    }

    [Fact]
    public void RepeatingTheDisputeFlagWithTheCurrentVersionIsRejected()
    {
        var current = Confirmed();
        var opened = Order.SetDispute(current, current.Version, true, Now);
        Assert.Equal(ErrorCodes.StateConflict,
            Assert.Throws<ContractFailure>(() => Order.SetDispute(opened, opened.Version, true, Now)).Code);
        var resolved = Order.SetDispute(opened, opened.Version, false, Now);
        Assert.False(resolved.HasOpenDispute);
        Assert.Equal(OrderState.Confirmed, resolved.State);
        Assert.Equal(current.Version + 2, resolved.Version);
    }

    private static OrderRecord Confirmed() => new(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(1000m, "RUB"), OrderState.Confirmed, Now, Now);
}
