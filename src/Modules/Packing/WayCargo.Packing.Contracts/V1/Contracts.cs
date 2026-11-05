using System.Collections.Immutable;

using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;

namespace WayCargo.Packing.Contracts.V1;

public enum PackingStatus
{
    Feasible,
    ProvenInfeasible,
    NotFoundWithinBudget,
    NeedsManualReview
}

public enum LoadOperation
{
    Pickup,
    Delivery
}

public sealed record Move(Guid StopId, Guid CargoId, Guid PieceId, LoadOperation Kind);

public sealed record Placement(Guid PieceId, int Xmm, int Ymm, int Zmm, Orientation Orientation);

public sealed record PackingInput(VehicleSpecSnapshot Vehicle, ImmutableArray<Piece> Pieces,
    ImmutableArray<Placement> Onboard, ImmutableArray<Move> RemainingMoves);

public sealed record PackingStep(Move Move, Placement Placement);

public sealed record PackingPlan(string AlgorithmVersion, string InputHash,
    ImmutableArray<PackingStep> Steps);

public sealed record PackingResult(PackingStatus Status, PackingPlan? Plan,
    ImmutableArray<string> Reasons);

public sealed record Verification(bool Passed, ImmutableArray<string> Violations);

public interface ILoadFeasibilityStrategy
{
    PackingResult Solve(PackingInput input, int maxExpansions, CancellationToken ct);
}

public interface ILoadPlanVerifier
{
    Verification Verify(PackingInput input, PackingPlan plan, CancellationToken ct);
}
