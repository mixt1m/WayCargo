using WayCargo.Administration.Application;
using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Reviews.Application;

namespace WayCargo.Orders.Tests;

public sealed class A06RuleTests
{
    [Theory]
    [InlineData(OrderState.Confirmed, false)]
    [InlineData(OrderState.Loaded, true)]
    [InlineData(OrderState.InTransit, true)]
    [InlineData(OrderState.Delivered, true)]
    [InlineData(OrderState.Closed, false)]
    [InlineData(OrderState.Cancelled, false)]
    public void DisputeStateFollowsOrderLifecycle(OrderState state, bool allowed) =>
        Assert.Equal(allowed, DisputeRules.CanOpen(state));

    [Theory]
    [InlineData(DocumentPurpose.DeliveryEvidence, DocumentState.Available, false)]
    [InlineData(DocumentPurpose.DisputeEvidence, DocumentState.Pending, false)]
    [InlineData(DocumentPurpose.DisputeEvidence, DocumentState.Available, true)]
    public void DisputeRequiresAvailableEvidenceOfTheCorrectPurpose(DocumentPurpose purpose, DocumentState state, bool allowed)
    {
        var owner = Guid.NewGuid();
        var order = Guid.NewGuid();
        var document = new DocumentSnapshot(Guid.NewGuid(), 1, owner, order, purpose, state);
        Assert.Equal(allowed, DisputeRules.CanAttach(document, owner, order));
        Assert.False(DisputeRules.CanAttach(document, Guid.NewGuid(), order));
        Assert.False(DisputeRules.CanAttach(document, owner, Guid.NewGuid()));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void ReviewRatingUsesInclusiveOneThroughFive(int rating, bool valid)
    {
        if (valid) ReviewRules.Validate(rating, null);
        else Assert.Equal(ErrorCodes.InvalidInput, Assert.Throws<ContractFailure>(() => ReviewRules.Validate(rating, null)).Code);
    }
}
