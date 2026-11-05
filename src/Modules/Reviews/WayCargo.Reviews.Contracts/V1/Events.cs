using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Reviews.Contracts.V1;

public sealed record ReviewModerated(Guid ReviewId, Guid OrderId) : IIntegrationEventPayload;

public static class ReviewsEventTypes
{
    public const string Moderated = "review.moderated.v1";
}
