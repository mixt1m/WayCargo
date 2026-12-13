using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;

namespace WayCargo.Matching.Application;

internal static class CargoFit
{
    public static decimal Check(CargoSnapshot cargo, VehicleSpecSnapshot vehicle)
    {
        if (vehicle.Interior is not { } body) throw new ContractFailure(ErrorCodes.NeedsManualReview);
        decimal volume = (decimal)body.LengthMm * body.WidthMm * body.HeightMm / 1_000_000_000;
        if (cargo.TotalMassKg > vehicle.MaxPayloadKg || cargo.TotalVolumeM3 > volume)
            throw new ContractFailure(ErrorCodes.ProvenInfeasible);
        if (cargo.Pieces.Length > 128) throw new ContractFailure(ErrorCodes.NotFoundWithinBudget);
        foreach (var piece in cargo.Pieces)
        {
            if (!piece.ConstraintsKnown || piece.Shape != "Cuboid" || piece.Size is not { } size)
                throw new ContractFailure(ErrorCodes.NeedsManualReview);
            // Sorting the three sides gives a necessary fit condition over all orthogonal rotations.
            if (new[] { size.LengthMm, size.WidthMm, size.HeightMm }.Order()
                .Zip(new[] { body.LengthMm, body.WidthMm, body.HeightMm }.Order()).Any(p => p.First > p.Second))
                throw new ContractFailure(ErrorCodes.ProvenInfeasible);
            if (piece.IncompatibleTags.Intersect(vehicle.Tags, StringComparer.Ordinal).Any() ||
                piece.RequiredTemperature is { } required && vehicle.OperatingRange is { } range &&
                (required.MinCelsius > range.MaxCelsius || required.MaxCelsius < range.MinCelsius))
                throw new ContractFailure(ErrorCodes.ProvenInfeasible);
        }

        return volume;
    }
}
