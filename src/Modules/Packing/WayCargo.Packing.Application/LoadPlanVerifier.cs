using WayCargo.Packing.Contracts.V1;

namespace WayCargo.Packing.Application;

public sealed class LoadPlanVerifier : ILoadPlanVerifier
{
    public Verification Verify(PackingInput input, PackingPlan plan, CancellationToken ct)
    {
        if (PackingModel.Inspect(input, ct) is { } failure) return new(false, failure.Reasons);
        if (plan is null || plan.Steps.IsDefault || plan.Steps.Length != input.RemainingMoves.Length ||
            plan.AlgorithmVersion != PackingModel.Version || plan.InputHash != PackingModel.Hash(input))
            return new(false, ["PlanHeaderMismatch"]);

        var pieces = input.Pieces.ToDictionary(p => p.Id);
        List<Box> board = [];
        foreach (var at in input.Onboard)
        {
            var p = pieces[at.PieceId];
            if (!p.AllowedOrientations.Contains(at.Orientation)) return new(false, ["OnboardOrientation"]);
            board.Add(new(p, at, Box.Orient(p.Size!, at.Orientation)));
        }
        if (LoadPhysics.State(input.Vehicle, board, ct) is { } initial) return new(false, [initial]);

        for (int i = 0; i < plan.Steps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = plan.Steps[i];
            var move = input.RemainingMoves[i];
            if (step?.Move != move || step.Placement?.PieceId != move.PieceId)
                return new(false, ["MoveMismatch"]);
            var p = pieces[move.PieceId];
            var at = step.Placement;
            if (!p.AllowedOrientations.Contains(at.Orientation)) return new(false, ["ForbiddenOrientation"]);
            var box = new Box(p, at, Box.Orient(p.Size!, at.Orientation));
            if (LoadPhysics.Access(input.Vehicle.Door!, box, board) is { } access) return new(false, [access]);
            if (move.Kind == LoadOperation.Pickup) board.Add(box);
            else
            {
                var index = board.FindIndex(b => b.At.PieceId == p.Id);
                if (index < 0 || board[index].At != at) return new(false, ["MovedOnboardPiece"]);
                board.RemoveAt(index);
            }

            if (LoadPhysics.State(input.Vehicle, board, ct) is { } violation) return new(false, [violation]);
        }
        return new(true, []);
    }
}
