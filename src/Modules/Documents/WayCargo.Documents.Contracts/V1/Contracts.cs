using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Documents.Contracts.V1;

public enum DocumentPurpose
{
    DriverLicense,
    VehicleDocument,
    DeliveryEvidence,
    DisputeEvidence
}

public enum DocumentState
{
    Pending,
    Approved,
    Rejected,
    Available
}

public sealed record DocumentSnapshot(Guid Id, long Version, Guid OwnerId, Guid SubjectId,
    DocumentPurpose Purpose, DocumentState State);

public sealed record DocumentEligibility(Guid DriverDocumentId, long DriverDocumentVersion,
    Guid VehicleDocumentId, long VehicleDocumentVersion);

public interface IDocumentReader
{
    Task<DocumentSnapshot?> GetAsync(Guid documentId, ReadMode mode, CancellationToken ct);
    Task<DocumentEligibility?> GetEligibilityAsync(Guid driverId, Guid vehicleId, ReadMode mode,
        CancellationToken ct);
}
