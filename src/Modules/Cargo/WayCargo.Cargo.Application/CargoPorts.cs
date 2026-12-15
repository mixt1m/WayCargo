using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;

namespace WayCargo.Cargo.Application;

// The shared PostgreSQL transaction of a command: idempotency, database clock and Outbox.
public interface ICargoTransaction
{
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, Func<T, bool> shouldCommit, CancellationToken ct);

    bool InTransaction { get; }

    // clock_timestamp(): the actual time after waiting for locks.
    Task<DateTimeOffset> UtcNowAsync(CancellationToken ct);

    // Null when the key is now reserved by this transaction; otherwise the earlier request.
    Task<CargoReplay?> ReserveAsync(CargoRequestKey key, CancellationToken ct);

    Task CompleteAsync(CargoRequestKey key, CargoDetails response, CancellationToken ct);

    Task AppendAsync(IntegrationEvent<CargoChanged> message, CancellationToken ct);
}

public sealed record CargoRequestKey(Guid ActorId, string Operation, string Key, string RequestHash);

public sealed record CargoReplay(string RequestHash, CargoDetails? Response);

public sealed record CargoPageRequest(Guid? After, int Limit);

public interface ICargoStore
{
    // ForUpdate locks the listing row until the shared transaction ends.
    Task<CargoListingState?> GetAsync(Guid id, ReadMode mode, CancellationToken ct);

    Task<ImmutableArray<CargoListingState>> GetManyAsync(ImmutableArray<Guid> ids, CancellationToken ct);
    Task<ImmutableDictionary<Guid, long>> GetPublishedVersionsAsync(ImmutableArray<Guid> ids, CancellationToken ct);

    Task InsertAsync(CargoListingState listing, CancellationToken ct);

    // Optimistic as well as locked: the row must still have expectedVersion.
    Task UpdateAsync(CargoListingState listing, long expectedVersion, bool termsChanged, CancellationToken ct);

    Task<ImmutableArray<CargoListingState>> ListByOwnerAsync(Guid ownerId, CargoState? state, CargoPageRequest page,
        CancellationToken ct);

    // Published and not yet expired by the database clock, newest first.
    Task<ImmutableArray<CargoListingState>> ListPublishedAsync(CargoPageRequest page, CancellationToken ct);

    Task<ImmutableArray<Guid>> DueForExpiryAsync(int limit, CancellationToken ct);
}

public static class CargoOperations
{
    public const string Create = "cargo.create";
    public const string Publish = "cargo.publish";
    public const string Cancel = "cargo.cancel";
}

public static class CargoReasons
{
    public const string Revised = "CargoRevised";
    public const string Cancelled = "CargoCancelled";
    public const string Expired = "CargoExpired";
}

public sealed record CargoSettings
{
    public int MaxPageSize { get; init; } = 100;
    public int ExpiryBatchSize { get; init; } = 100;
    public TimeSpan ExpiryInterval { get; init; } = TimeSpan.FromSeconds(30);
}

// Owner view of the whole listing, including exact addresses and stable place IDs.
public sealed record CargoDetails(Guid Id, long Version, CargoState State, string Title, string? Description,
    CargoVisit Pickup, CargoVisit Delivery, ImmutableArray<CargoGroupDetails> Groups, Money Price,
    decimal TotalMassKg, decimal TotalVolumeM3, int PieceCount, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt,
    DateTimeOffset? ExpiresAt, Guid? AssignedOrderId);

public sealed record CargoGroupDetails(Guid Id, int Quantity, string Shape, SizeMm? Size, decimal MassKg,
    decimal VolumeM3, decimal? DeclaredVolumeM3, ImmutableArray<Orientation> AllowedOrientations, bool Stackable,
    decimal? MaxTopMassKg, bool UniformMass, Temperature? RequiredTemperature,
    ImmutableArray<string> Tags, ImmutableArray<string> IncompatibleTags, bool ConstraintsKnown,
    ImmutableArray<Guid> PieceIds);

// What a carrier sees before being chosen: the settlement, an area rounded to about 10 km, windows and places.
public sealed record CargoCard(Guid Id, long Version, string Title, string? Description, CargoArea Pickup,
    CargoArea Delivery, ImmutableArray<CargoCardGroup> Groups, Money Price, decimal TotalMassKg, decimal TotalVolumeM3,
    int PieceCount, DateTimeOffset ExpiresAt);

public sealed record PublishedCargoPublication(CargoCard Cargo, Place Pickup, Place Delivery, Guid ShipperId,
    string? ShipperDisplayName);

public sealed record CargoArea(string Locality, Point ApproximateLocation, string TimeZoneId,
    Window Window, long ServiceSeconds);

public sealed record CargoCardGroup(int Quantity, string Shape, SizeMm? Size, decimal MassKg,
    decimal VolumeM3, ImmutableArray<Orientation> AllowedOrientations, bool Stackable, decimal? MaxTopMassKg,
    Temperature? RequiredTemperature, ImmutableArray<string> Tags, bool ConstraintsKnown);

public sealed record CargoPage<T>(ImmutableArray<T> Items, Guid? NextId);

public static class CargoViews
{
    public static CargoDetails Details(CargoListingState state) => new(state.Id, state.Version, state.State,
        state.Terms.Title, state.Terms.Description, state.Terms.Pickup, state.Terms.Delivery,
        [.. state.Terms.Groups.Select(group => new CargoGroupDetails(group.Id, group.Quantity, group.Shape,
            group.Size, group.MassKg, CargoMath.PieceVolume(group), group.DeclaredVolumeM3,
            group.AllowedOrientations, group.Stackable, group.MaxTopMassKg, group.UniformMass,
            group.RequiredTemperature, group.Tags, group.IncompatibleTags, group.ConstraintsKnown, group.PieceIds))],
        state.Terms.Price, CargoListing.TotalMassKg(state.Terms.Groups), CargoListing.TotalVolumeM3(state.Terms.Groups),
        state.Terms.Groups.Sum(group => group.Quantity), state.CreatedAt, state.PublishedAt, state.ExpiresAt,
        state.AssignedOrderId);

    public static CargoCard Card(CargoListingState state) => new(state.Id, state.Version, state.Terms.Title,
        state.Terms.Description, Area(state.Terms.Pickup), Area(state.Terms.Delivery),
        [.. state.Terms.Groups.Select(group => new CargoCardGroup(group.Quantity, group.Shape,
            group.Size, group.MassKg, CargoMath.PieceVolume(group), group.AllowedOrientations,
            group.Stackable, group.MaxTopMassKg, group.RequiredTemperature, group.Tags, group.ConstraintsKnown))],
        state.Terms.Price, CargoListing.TotalMassKg(state.Terms.Groups), CargoListing.TotalVolumeM3(state.Terms.Groups),
        state.Terms.Groups.Sum(group => group.Quantity), state.ExpiresAt ?? state.CreatedAt);

    private static CargoArea Area(CargoVisit visit) => new(visit.Locality,
        new(Math.Round(visit.Place.Location.Latitude, 1), Math.Round(visit.Place.Location.Longitude, 1)),
        visit.Place.TimeZoneId, visit.Window, visit.ServiceSeconds);
}
