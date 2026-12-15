using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.Cargo.Contracts.V1;

public enum CargoState
{
    Draft,
    Published,
    Assigned,
    Completed,
    Cancelled,
    Expired
}

public enum Orientation
{
    XYZ,
    XZY,
    YXZ,
    YZX,
    ZXY,
    ZYX
}

public sealed record Place(Point Location, string DisplayAddress, string TimeZoneId);

public sealed record Visit(Place Place, Window Window, long ServiceSeconds);

public sealed record Piece(Guid Id, string Shape, SizeMm? Size, decimal MassKg, decimal VolumeM3,
    ImmutableArray<Orientation> AllowedOrientations, bool Stackable, decimal? MaxTopMassKg,
    bool UniformMass, Temperature? RequiredTemperature, ImmutableArray<string> Tags,
    ImmutableArray<string> IncompatibleTags, bool ConstraintsKnown);

public sealed record CargoSnapshot(Guid Id, long Version, Guid ShipperId, CargoState State,
    Visit Pickup, Visit Delivery, ImmutableArray<Piece> Pieces, decimal TotalMassKg,
    decimal TotalVolumeM3, Money OfferPrice, DateTimeOffset ExpiresAt);

public interface ICargoReadService
{
    Task<CargoSnapshot?> GetAsync(Guid cargoId, ReadMode mode, CancellationToken ct);
    Task<ImmutableArray<CargoSnapshot>> GetPublishedAsync(ImmutableArray<Guid> cargoIds,
        CancellationToken ct);

    async Task<ImmutableDictionary<Guid, long>> GetPublishedVersionsAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct) =>
        (await GetPublishedAsync(cargoIds, ct)).Where(cargo => cargo.State == CargoState.Published)
            .ToImmutableDictionary(cargo => cargo.Id, cargo => cargo.Version);
}

public interface ICargoTitleReader
{
    Task<ImmutableDictionary<Guid, string>> GetAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct);
}

public interface ICargoAssignmentPort
{
    Task AssignAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct);
    Task CancelAssignmentAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct);
    Task CompleteAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct);
}
