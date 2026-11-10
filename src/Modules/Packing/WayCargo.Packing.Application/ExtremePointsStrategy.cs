using Microsoft.Extensions.DependencyInjection;

using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Packing.Contracts.V1;

namespace WayCargo.Packing.Application;

public static class PackingRegistration
{
    public static IServiceCollection AddPacking(this IServiceCollection services) =>
        services.AddSingleton<ILoadFeasibilityStrategy, ExtremePointsStrategy>()
            .AddSingleton<ILoadPlanVerifier, LoadPlanVerifier>();
}

public sealed class ExtremePointsStrategy : ILoadFeasibilityStrategy
{
    public PackingResult Solve(PackingInput input, int maxExpansions, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxExpansions);
        if (PackingModel.Inspect(input, ct) is { } failure) return failure;

        var pieces = input.Pieces.ToDictionary(p => p.Id);
        List<Box> board = [];
        foreach (var at in input.Onboard)
        {
            var p = pieces[at.PieceId];
            if (!p.AllowedOrientations.Contains(at.Orientation))
                return new(PackingStatus.NeedsManualReview, null, ["OnboardOrientation"]);
            board.Add(new(p, at, Box.Orient(p.Size!, at.Orientation)));
        }
        if (LoadPhysics.State(input.Vehicle, board, ct) is { } initial)
            return new(PackingStatus.NeedsManualReview, null, [initial]);

        var door = input.Vehicle.Door!;
        var body = input.Vehicle.Interior!;
        foreach (var piece in pieces.Values)
        {
            if (!piece.AllowedOrientations.Select(o => Box.Orient(piece.Size!, o)).Any(s =>
                s.LengthMm <= body.LengthMm && s.WidthMm <= door.WidthMm && s.HeightMm <= door.HeightMm))
                return new(PackingStatus.ProvenInfeasible, null, ["NoOrientationFitsOpening"]);
        }

        PackingStep[] steps = new PackingStep[input.RemainingMoves.Length];
        var deliveries = input.RemainingMoves.Index().Where(pair => pair.Item.Kind == LoadOperation.Delivery)
            .ToDictionary(pair => pair.Item.PieceId, pair => pair.Index);
        int remaining = maxExpansions;
        if (!Search(0)) return new(PackingStatus.NotFoundWithinBudget, null,
            [remaining == 0 ? "ExpansionLimit" : "CandidateSetExhausted"]);

        PackingPlan plan = new(PackingModel.Version, PackingModel.Hash(input), [.. steps]);
        var check = new LoadPlanVerifier().Verify(input, plan, ct);
        return check.Passed ? new(PackingStatus.Feasible, plan, []) :
            new(PackingStatus.NeedsManualReview, null, check.Violations);

        bool Search(int index)
        {
            ct.ThrowIfCancellationRequested();
            if (index == steps.Length) return true;
            if (remaining == 0) return false;
            var move = input.RemainingMoves[index];
            if (move.Kind == LoadOperation.Delivery)
            {
                remaining--;
                int slot = board.FindIndex(b => b.At.PieceId == move.PieceId);
                var b = board[slot];
                if (LoadPhysics.Access(door, b, board) != null) return false;
                steps[index] = new(move, b.At);
                board.RemoveAt(slot);
                bool solved = LoadPhysics.State(input.Vehicle, board, ct) == null && Search(index + 1);
                board.Insert(slot, b);
                return solved;
            }

            var piece = pieces[move.PieceId];
            long preferredX = board.Where(b => deliveries[b.Piece.Id] > deliveries[piece.Id])
                .Select(b => b.Right).DefaultIfEmpty().Max();
            foreach (var b in Candidates(input.Vehicle, piece, board, preferredX))
            {
                ct.ThrowIfCancellationRequested();
                if (remaining == 0) break;
                remaining--;
                if (LoadPhysics.Access(door, b, board) != null) continue;
                board.Add(b);
                steps[index] = new(move, b.At);
                bool solved = LoadPhysics.State(input.Vehicle, board, ct) == null && Search(index + 1);
                board.RemoveAt(board.Count - 1);
                if (solved) return true;
            }
            return false;
        }
    }

    // Project faces onto the three axes, including the opposite wall and jambs.
    // Enumerate their Cartesian product lazily. Include a centred longitudinal anchor
    // because a load balanced between the axles need not touch another box or wall.
    private static IEnumerable<Box> Candidates(VehicleSpecSnapshot v, Piece p, List<Box> board, long preferredX)
    {
        var door = v.Door!;
        var body = v.Interior!;
        foreach (var orientation in p.AllowedOrientations.Order().DistinctBy(o => Box.Orient(p.Size!, o)))
        {
            var s = Box.Orient(p.Size!, orientation);
            int lastX = body.LengthMm - s.LengthMm;
            int lastY = door.LeftMm + door.WidthMm - s.WidthMm;
            if (lastX < 0 || lastY < door.LeftMm || s.HeightMm > door.HeightMm) continue;
            SortedSet<int> xs = [0, lastX, lastX / 2];
            SortedSet<int> ys = [door.LeftMm, lastY];
            SortedSet<int> zs = [door.BottomMm];
            foreach (var b in board)
            {
                Add(xs, b.Right, 0, lastX);
                Add(xs, b.X, 0, lastX);
                Add(xs, b.X - s.LengthMm, 0, lastX);
                Add(ys, b.Side, door.LeftMm, lastY);
                Add(ys, b.Y, door.LeftMm, lastY);
                Add(ys, b.Y - s.WidthMm, door.LeftMm, lastY);
                Add(zs, b.Top, door.BottomMm, door.BottomMm + door.HeightMm - s.HeightMm);
            }
            // Start immediately behind loads scheduled to stay longer. Preserve free
            // space at the door for later pickups, then try the remaining anchors.
            int[] orderedX = [.. xs.OrderBy(x => x < preferredX).ThenBy(x => x)];
            foreach (int z in zs)
                foreach (int y in ys)
                    foreach (int x in orderedX)
                        yield return new(p, new(p.Id, x, y, z, orientation), s);
        }
    }

    private static void Add(SortedSet<int> values, long coordinate, int min, int max)
    {
        if (coordinate >= min && coordinate <= max) values.Add((int)coordinate);
    }
}
