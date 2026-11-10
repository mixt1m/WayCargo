using System.Collections.Immutable;
using System.Numerics;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Packing.Contracts.V1;

namespace WayCargo.Packing.Application;

internal static class PackingModel
{
    internal const string Version = "extreme-points-v1";
    internal const int MaxPieces = 128;

    internal static BigInteger Volume(SizeMm s) => (BigInteger)s.LengthMm * s.WidthMm * s.HeightMm;

    private static bool Positive(SizeMm? s) => s is { LengthMm: > 0, WidthMm: > 0, HeightMm: > 0 };
    private static bool Mass(decimal m) => m is >= 0 and <= 999_999_999_999_999.999m &&
        decimal.Round(m, 3) == m;
    private static bool Tags(ImmutableArray<string> tags) => !tags.IsDefault && tags.Length <= 32 &&
        tags.All(t => !string.IsNullOrWhiteSpace(t) && t.Length <= 100);
    private static bool Range(Temperature? t) => t is null || t.MinCelsius <= t.MaxCelsius;

    internal static string Hash(PackingInput input) => WireJson.Sha256(input with
    {
        Vehicle = input.Vehicle with
        {
            Supports = [.. input.Vehicle.Supports.OrderBy(s => s.Xmm)],
            Tags = Sorted(input.Vehicle.Tags)
        },
        Pieces = [.. input.Pieces.OrderBy(p => p.Id).Select(p => p with
        {
            AllowedOrientations = [.. p.AllowedOrientations.Distinct().Order()],
            Tags = Sorted(p.Tags),
            IncompatibleTags = Sorted(p.IncompatibleTags)
        })],
        Onboard = [.. input.Onboard.OrderBy(p => p.PieceId)]
    });

    private static ImmutableArray<string> Sorted(ImmutableArray<string> values) =>
        [.. values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    internal static PackingResult? Inspect(PackingInput input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (input is null || input.Vehicle is null || input.Pieces.IsDefault || input.Onboard.IsDefault ||
            input.RemainingMoves.IsDefault)
            return Manual("IncompleteInput");
        if (input.Pieces.Length > MaxPieces || input.Onboard.Length > MaxPieces ||
            input.RemainingMoves.Length > MaxPieces * 2)
            return new(PackingStatus.NotFoundWithinBudget, null, ["InputSizeBudget"]);

        if (VehicleFailure(input.Vehicle) is { } vehicleFailure) return vehicleFailure;

        Dictionary<Guid, Piece> pieces = [];
        foreach (var piece in input.Pieces)
        {
            ct.ThrowIfCancellationRequested();
            if (PieceFailure(piece, input.Vehicle) is { } pieceFailure) return pieceFailure;
            if (!pieces.TryAdd(piece.Id, piece)) return Manual("DuplicatePiece");
        }

        return CheckManifest(input, pieces, ct);
    }

    private static PackingResult? VehicleFailure(VehicleSpecSnapshot v)
    {
        if (v.BodyKind != "Box" || !Positive(v.Interior) || v.Door is not { } door ||
            door.LeftMm < 0 || door.BottomMm < 0 || door.WidthMm <= 0 || door.HeightMm <= 0 ||
            (long)door.LeftMm + door.WidthMm > v.Interior!.WidthMm ||
            (long)door.BottomMm + door.HeightMm > v.Interior.HeightMm)
            return Manual("UnsupportedBodyOrDoor");
        if (v.Supports.IsDefault || v.Supports.Length != 2 || v.Supports.Any(s => s is null ||
            !Mass(s.TareReactionKg) || !Mass(s.MaxReactionKg) || s.MaxReactionKg <= 0 ||
            s.TareReactionKg > s.MaxReactionKg) || v.Supports[0].Xmm == v.Supports[1].Xmm ||
            v.TareKg is not { } tare || !Mass(tare) || tare != v.Supports.Sum(s => s.TareReactionKg))
            return Manual("UnknownSupportModel");
        if (!Mass(v.MaxGrossKg) || !Mass(v.MaxPayloadKg) || v.MaxPayloadKg <= 0 ||
            tare + v.MaxPayloadKg > v.MaxGrossKg || !Range(v.OperatingRange) || !Tags(v.Tags))
            return Manual("InvalidVehicleLimits");

        return null;
    }

    private static PackingResult? PieceFailure(Piece p, VehicleSpecSnapshot v)
    {
        if (p is null || p.Id == Guid.Empty || p.Shape != "Cuboid" || !Positive(p.Size) ||
            !p.UniformMass || !p.ConstraintsKnown)
            return Manual("UnknownPieceModel");
        if (!Mass(p.MassKg) || p.MassKg <= 0 || (decimal)Volume(p.Size!) / 1_000_000_000m != p.VolumeM3)
            return Manual("InvalidPieceMassOrVolume");
        if (p.AllowedOrientations.IsDefaultOrEmpty || p.AllowedOrientations.Length > 6 ||
            !p.AllowedOrientations.All(Enum.IsDefined) || !Tags(p.Tags) || !Tags(p.IncompatibleTags) ||
            !Range(p.RequiredTemperature) || (p.RequiredTemperature != null && v.OperatingRange == null) ||
            (p.Stackable && p.MaxTopMassKg == null) || (p.MaxTopMassKg is { } top && !Mass(top)))
            return Manual("InvalidPieceConstraints");
        return null;
    }

    private static PackingResult? CheckManifest(PackingInput input, Dictionary<Guid, Piece> pieces,
        CancellationToken ct)
    {
        HashSet<Guid> aboard = [];
        foreach (var at in input.Onboard)
            if (at is null || !pieces.ContainsKey(at.PieceId) || !aboard.Add(at.PieceId))
                return Manual("InvalidOnboardManifest");

        var seen = aboard.ToHashSet();
        Dictionary<Guid, Guid> owners = [];
        Dictionary<Guid, (Guid Cargo, LoadOperation Kind)> stops = [];
        Guid previous = Guid.Empty;
        foreach (var m in input.RemainingMoves)
        {
            if (m is null || m.CargoId == Guid.Empty || m.StopId == Guid.Empty || !pieces.ContainsKey(m.PieceId) ||
                !Enum.IsDefined(m.Kind) || (owners.TryGetValue(m.PieceId, out var owner) && owner != m.CargoId))
                return Manual("InvalidMove");
            owners[m.PieceId] = m.CargoId;
            if (stops.TryGetValue(m.StopId, out var stop) && (previous != m.StopId || stop != (m.CargoId, m.Kind)))
                return Manual("InvalidStopSequence");
            stops[m.StopId] = (m.CargoId, m.Kind);
            previous = m.StopId;
            if (m.Kind == LoadOperation.Pickup)
            {
                if (!seen.Add(m.PieceId)) return Manual("RepeatedPickup");
                aboard.Add(m.PieceId);
            }
            else if (!aboard.Remove(m.PieceId)) return Manual("DeliveryBeforePickup");
        }
        if (seen.Count != pieces.Count || aboard.Count != 0) return Manual("IncompleteManifest");

        // These constraints depend only on the manifest, so failure is a proof for every placement.
        aboard.UnionWith(input.Onboard.Select(a => a.PieceId));
        string? reason = ManifestViolation(input.Vehicle, aboard.Select(id => pieces[id]));
        foreach (var m in input.RemainingMoves)
        {
            ct.ThrowIfCancellationRequested();
            if (reason != null) break;
            if (m.Kind == LoadOperation.Delivery) aboard.Remove(m.PieceId);
            else
            {
                aboard.Add(m.PieceId);
                reason = ManifestViolation(input.Vehicle, aboard.Select(id => pieces[id]));
            }
        }
        return reason == null ? null : new(PackingStatus.ProvenInfeasible, null, [reason]);
    }

    private static string? ManifestViolation(VehicleSpecSnapshot v, IEnumerable<Piece> pieces)
    {
        decimal mass = 0;
        BigInteger volume = 0;
        decimal min = v.OperatingRange?.MinCelsius ?? decimal.MinValue;
        decimal max = v.OperatingRange?.MaxCelsius ?? decimal.MaxValue;
        HashSet<string> tags = [.. v.Tags];
        HashSet<string> forbidden = [];
        foreach (var p in pieces)
        {
            mass += p.MassKg;
            volume += Volume(p.Size!);
            if (p.RequiredTemperature is { } t)
            {
                min = Math.Max(min, t.MinCelsius);
                max = Math.Min(max, t.MaxCelsius);
            }
            if (p.IncompatibleTags.Any(tags.Contains) || p.Tags.Any(forbidden.Contains))
                return "IncompatibleTags";
            tags.UnionWith(p.Tags);
            forbidden.UnionWith(p.IncompatibleTags);
        }
        if (min > max) return "TemperatureConflict";
        if (mass > v.MaxPayloadKg || mass + v.TareKg > v.MaxGrossKg) return "MassLimit";
        return volume > Volume(v.Interior!) ? "VolumeLimit" : null;
    }

    private static PackingResult Manual(string reason) => new(PackingStatus.NeedsManualReview, null, [reason]);
}
