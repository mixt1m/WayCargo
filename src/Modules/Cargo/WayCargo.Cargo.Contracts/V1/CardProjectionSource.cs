namespace WayCargo.Cargo.Contracts.V1;

public sealed record PublicCargoCardSnapshot(Guid Id, long Version, string PickupLocality, string DeliveryLocality,
    DateTimeOffset PickupEnd, DateTimeOffset DeliveryEnd, DateTimeOffset ExpiresAt,
    decimal MassKg, decimal VolumeM3, decimal PriceAmount, string Currency);

// A null Card is a tombstone carrying the current listing version.
public sealed record CargoCardRevision(Guid Id, long Version, PublicCargoCardSnapshot? Card);

public interface ICargoCardProjectionSource
{
    Task<CargoCardRevision?> FindAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<CargoCardRevision>> ScanAsync(Guid? after, int limit, CancellationToken ct);
}
