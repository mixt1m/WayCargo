using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Documents.Contracts.V1;

public sealed record DocumentReviewed(Guid DocumentId, Guid OwnerId, Guid SubjectId,
    DocumentPurpose Purpose, DocumentState State) : IIntegrationEventPayload;

public static class DocumentsEventTypes
{
    public const string Reviewed = "document.reviewed.v1";
}
