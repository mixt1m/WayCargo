using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.Fleet.Contracts.V1;

public sealed record RearDoor(int LeftMm, int BottomMm, int WidthMm, int HeightMm);

public sealed record Support(int Xmm, decimal TareReactionKg, decimal MaxReactionKg);

public sealed record VehicleSpecSnapshot(Guid Id, long Version, Guid DriverId, bool Active,
    string BodyKind, SizeMm? Interior, RearDoor? Door, decimal MaxPayloadKg, decimal MaxGrossKg,
    SizeMm? Exterior, decimal? TareKg, ImmutableArray<Support> Supports,
    Temperature? OperatingRange, ImmutableArray<string> Tags);

public interface IVehicleReadService
{
    Task<VehicleSpecSnapshot?> GetAsync(Guid vehicleId, ReadMode mode, CancellationToken ct);
}
