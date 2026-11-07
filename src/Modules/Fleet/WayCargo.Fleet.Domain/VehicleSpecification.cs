using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Fleet.Contracts.V1;

namespace WayCargo.Fleet.Domain;

public sealed record VehicleSpecification(string BodyKind, SizeMm? Interior, RearDoor? Door,
    decimal MaxPayloadKg, decimal MaxGrossKg, SizeMm? Exterior, decimal? TareKg,
    ImmutableArray<Support> Supports, Temperature? OperatingRange, ImmutableArray<string> Tags)
{
    public const int MaxSupports = 16;
    public const int MaxTags = 32;
    public const int MaxLabelLength = 100;
    public const decimal MaxMassKg = 999_999_999_999_999.999m;

    public static bool IsMass(decimal value) => value >= 0 && value <= MaxMassKg &&
        ((decimal.GetBits(value)[3] >> 16) & 0xFF) <= 3;

    public static bool IsSize(SizeMm size) => size.LengthMm > 0 && size.WidthMm > 0 && size.HeightMm > 0;

    public bool IsDoorValid() => Door is null || (Interior is not null &&
        Door.LeftMm >= 0 && Door.BottomMm >= 0 && Door.WidthMm > 0 && Door.HeightMm > 0 &&
        (long)Door.LeftMm + Door.WidthMm <= Interior.WidthMm &&
        (long)Door.BottomMm + Door.HeightMm <= Interior.HeightMm);

    public bool AreMassLimitsConsistent() => MaxPayloadKg <= MaxGrossKg &&
        (TareKg is null || TareKg <= MaxGrossKg - MaxPayloadKg);

    public bool AreSupportsValid()
    {
        if (Supports.IsDefault || Supports.Length > MaxSupports)
        {
            return false;
        }

        HashSet<int> positions = [];
        decimal totalTare = 0;
        foreach (var support in Supports)
        {
            // The longitudinal origin is the front wall. An axle can lie outside the cargo zone.
            if (support is null || !positions.Add(support.Xmm) || !IsMass(support.TareReactionKg) ||
                !IsMass(support.MaxReactionKg) || support.MaxReactionKg <= 0 ||
                support.TareReactionKg > support.MaxReactionKg)
            {
                return false;
            }

            totalTare += support.TareReactionKg;
        }

        return Supports.IsEmpty || (totalTare <= MaxGrossKg && (TareKg is null || totalTare == TareKg));
    }

    public VehicleSpecification Normalize() => this with
    {
        BodyKind = BodyKind.Trim(),
        Supports = [.. Supports.OrderBy(support => support.Xmm)],
        Tags = [.. Tags.Select(tag => tag.Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]
    };

    internal bool Matches(VehicleSpecification other) =>
        BodyKind == other.BodyKind && Interior == other.Interior && Door == other.Door &&
        MaxPayloadKg == other.MaxPayloadKg && MaxGrossKg == other.MaxGrossKg && Exterior == other.Exterior &&
        TareKg == other.TareKg && OperatingRange == other.OperatingRange &&
        Supports.SequenceEqual(other.Supports) && Tags.SequenceEqual(other.Tags);

    public static VehicleSpecification FromSnapshot(VehicleSpecSnapshot snapshot) =>
        new(snapshot.BodyKind, snapshot.Interior, snapshot.Door, snapshot.MaxPayloadKg, snapshot.MaxGrossKg,
            snapshot.Exterior, snapshot.TareKg, snapshot.Supports, snapshot.OperatingRange, snapshot.Tags);
}
