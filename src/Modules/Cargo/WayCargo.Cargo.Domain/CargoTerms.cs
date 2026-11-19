using System.Collections.Immutable;
using System.Numerics;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;

namespace WayCargo.Cargo.Domain;

// Locality is the public, generalized part of an address shown before assignment.
public sealed record CargoVisit(Place Place, string Locality, Window Window, long ServiceSeconds)
{
    public Visit ToContract() => new(Place, Window, ServiceSeconds);
}

// One line of the cargo form: Quantity identical physical places. PieceIds are stable
// across edits and calculations; there is exactly one ID per physical place.
public sealed record CargoGroup(Guid Id, int Quantity, string Shape, SizeMm? Size, decimal MassKg,
    decimal? DeclaredVolumeM3, ImmutableArray<Orientation> AllowedOrientations, bool Stackable,
    decimal? MaxTopMassKg, bool UniformMass, Temperature? RequiredTemperature, ImmutableArray<string> Tags,
    ImmutableArray<string> IncompatibleTags, bool ConstraintsKnown, ImmutableArray<Guid> PieceIds)
{
    public const string Cuboid = "Cuboid";
}

public sealed record CargoTerms(string Title, string? Description, CargoVisit Pickup, CargoVisit Delivery,
    ImmutableArray<CargoGroup> Groups, Money Price);

public static class CargoLimits
{
    public const int MaxGroups = 50;
    public const int MaxQuantity = 500;
    public const int MaxPieces = 500;
    public const int MaxDimensionMm = 30_000;
    public const decimal MaxPieceMassKg = 100_000m;
    public const decimal MaxTotalMassKg = 1_000_000m;
    public const decimal MaxDeclaredVolumeM3 = 1_000m;
    public const decimal MaxPrice = 1_000_000_000m;
    public const long MaxServiceSeconds = 86_400;
    public const int MaxTitleLength = 120;
    public const int MaxDescriptionLength = 2000;
    public const int MaxAddressLength = 300;
    public const int MaxLocalityLength = 100;
    public const int MaxTags = 16;
    public const int MaxTagLength = 50;
    public const decimal MinCelsius = -60m;
    public const decimal MaxCelsius = 60m;
    public static readonly TimeSpan MaxPublication = TimeSpan.FromDays(30);
}

public static class CargoMath
{
    private static readonly BigInteger CubicMillimetresPerCubicMetre = 1_000_000_000;
    private static readonly BigInteger MaxScaledVolume = BigInteger.Pow(10, 28) - 1;

    // Exact m³ of one cuboid: L·W·H / 10^9 with BigInteger, at most 9 decimals by construction.
    public static decimal CuboidVolumeM3(SizeMm size) => Volume(
        new BigInteger(size.LengthMm) * size.WidthMm * size.HeightMm);

    public static decimal Volume(BigInteger cubicMillimetres)
    {
        if (cubicMillimetres.Sign < 0 || cubicMillimetres > MaxScaledVolume)
        {
            throw new OverflowException("The volume does not fit numeric(28,9).");
        }

        var whole = BigInteger.DivRem(cubicMillimetres, CubicMillimetresPerCubicMetre, out var fraction);
        return (decimal)whole + (decimal)fraction / 1_000_000_000m;
    }

    public static bool HasScale(decimal value, int scale) => decimal.Round(value, scale) == value;

    public static decimal PieceVolume(CargoGroup group) =>
        group.Shape == CargoGroup.Cuboid && group.Size is { } size ? CuboidVolumeM3(size) : group.DeclaredVolumeM3 ?? 0m;
}
