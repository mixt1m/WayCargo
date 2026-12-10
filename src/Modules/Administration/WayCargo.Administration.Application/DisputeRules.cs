using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Administration.Application;

public static class DisputeRules
{
    public static bool IsParticipant(ActorSnapshot actor, Guid shipper, Guid driver) =>
        actor.Id == shipper && actor.Roles.Contains(BusinessRole.Shipper) ||
        actor.Id == driver && actor.Roles.Contains(BusinessRole.Driver);

    public static string Reason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 1000 || reason.Contains('\0'))
            throw new ContractFailure(ErrorCodes.InvalidInput);
        return reason.Trim();
    }

    public static Guid[] EvidenceIds(Guid[]? ids)
    {
        if (ids is null) return [];
        if (ids.Length > 20 || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new ContractFailure(ErrorCodes.InvalidInput);
        // Guid ordering compares the UUID fields as unsigned values, as PostgreSQL does.
        return [.. ids.Order()];
    }

    public static bool CanOpen(OrderState state) => state is OrderState.Loaded or OrderState.InTransit or OrderState.Delivered;

    public static bool CanAttach(DocumentSnapshot? document, Guid actor, Guid order) =>
        document is { Purpose: DocumentPurpose.DisputeEvidence, State: DocumentState.Available } &&
        document.OwnerId == actor && document.SubjectId == order;
}
