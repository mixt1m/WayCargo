using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Packing.Contracts.V1;

namespace WayCargo.Packing.Application;

internal sealed record Box(Piece Piece, Placement At, SizeMm Size)
{
    internal long X => At.Xmm;
    internal long Y => At.Ymm;
    internal long Z => At.Zmm;
    internal long Right => X + Size.LengthMm;
    internal long Side => Y + Size.WidthMm;
    internal long Top => Z + Size.HeightMm;

    internal static SizeMm Orient(SizeMm s, Orientation o) => o switch
    {
        Orientation.XYZ => s,
        Orientation.XZY => new(s.LengthMm, s.HeightMm, s.WidthMm),
        Orientation.YXZ => new(s.WidthMm, s.LengthMm, s.HeightMm),
        Orientation.YZX => new(s.WidthMm, s.HeightMm, s.LengthMm),
        Orientation.ZXY => new(s.HeightMm, s.LengthMm, s.WidthMm),
        Orientation.ZYX => new(s.HeightMm, s.WidthMm, s.LengthMm),
        _ => throw new ArgumentOutOfRangeException(nameof(o))
    };

    internal bool OverlapsCrossSection(Box b) => Y < b.Side && b.Y < Side && Z < b.Top && b.Z < Top;
    internal bool Supports(Box b) => Top == b.Z && X <= b.X && Right >= b.Right && Y <= b.Y && Side >= b.Side;
}

internal static class LoadPhysics
{
    internal static string? Access(RearDoor door, Box moving, List<Box> board)
    {
        if (moving.Y < door.LeftMm || moving.Z < door.BottomMm ||
            moving.Side > (long)door.LeftMm + door.WidthMm || moving.Top > (long)door.BottomMm + door.HeightMm)
            return "OutsideDoorOpening";
        return board.Any(b => b.At.PieceId != moving.At.PieceId && b.Right > moving.X &&
            moving.OverlapsCrossSection(b)) ? "BlockedDoorPath" : null;
    }

    internal static string? State(VehicleSpecSnapshot v, List<Box> board, CancellationToken ct)
    {
        var body = v.Interior!;
        var first = v.Supports[0];
        var second = v.Supports[1];
        if (first.Xmm > second.Xmm) (first, second) = (second, first);
        long twiceSpan = 2L * ((long)second.Xmm - first.Xmm);
        Int128 moment = 0;
        Int128 grams = 0;
        Dictionary<Guid, decimal> above = [];
        // Process descendants before parents so each mass is passed down exactly once.
        foreach (var b in board.OrderByDescending(item => item.Z))
        {
            ct.ThrowIfCancellationRequested();
            if (b.X < 0 || b.Y < 0 || b.Z < 0 || b.Right > body.LengthMm || b.Side > body.WidthMm ||
                b.Top > body.HeightMm) return "OutsideBody";
            Box? parent = null;
            foreach (var other in board)
            {
                if (ReferenceEquals(b, other)) continue;
                if (b.X < other.Right && other.X < b.Right && b.OverlapsCrossSection(other)) return "Overlap";
                if (other.Supports(b)) parent = other;
            }
            decimal load = above.GetValueOrDefault(b.Piece.Id);
            if (load > 0 && (!b.Piece.Stackable || load > b.Piece.MaxTopMassKg)) return "TopLoadLimit";
            if (b.Z != 0)
            {
                if (parent == null) return "MissingFullSupport";
                above[parent.Piece.Id] = above.GetValueOrDefault(parent.Piece.Id) + load + b.Piece.MassKg;
            }

            // Double the lever arm to keep half-millimetre centres exact. Compare scaled
            // integer reactions without dividing. 128 pieces * 10^18 g * 2^34 mm fits Int128.
            long mass = Grams(b.Piece.MassKg);
            grams += mass;
            moment += (Int128)mass * (2 * (b.X - first.Xmm) + b.Size.LengthMm);
        }
        Int128 rear = (Int128)Grams(second.TareReactionKg) * twiceSpan + moment;
        Int128 front = ((Int128)Grams(first.TareReactionKg) + grams) * twiceSpan - moment;
        if (rear < 0 || rear > (Int128)Grams(second.MaxReactionKg) * twiceSpan ||
            front < 0 || front > (Int128)Grams(first.MaxReactionKg) * twiceSpan)
            return "AxleReactionLimit";
        return null;
    }

    private static long Grams(decimal kg) => (long)(kg * 1000m);
}
