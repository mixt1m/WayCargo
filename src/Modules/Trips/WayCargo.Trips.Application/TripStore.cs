using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Application;

public interface ITripStore
{
    Task<Trip?> GetAsync(Guid id, ReadMode mode, CancellationToken ct);
    Task<ImmutableArray<TripListItem>> ListAsync(Guid driverId, Guid? after, int limit, CancellationToken ct);
    Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct);
    Task SaveAsync(Trip trip, long? expectedVersion, CancellationToken ct);
}

public sealed record TripListItem(Guid Id, Guid VehicleId, long Version, TripState State,
    DateTimeOffset Departure, DateTimeOffset LatestEnd, string Origin, string Destination);

public sealed record TripRequest(Guid DriverId, string Operation, string Key, string Hash);
public sealed record TripReplay(string Hash, Trip Response);

public interface ITripFingerprint
{
    string Sha256<T>(T value);
}

// The host implements this over its shared PostgreSQL transaction, idempotency and Outbox.
public interface ITripsCommandScope
{
    Task<Trip> ExecuteAsync(Func<CancellationToken, Task<Trip>> command, CancellationToken ct);
    // Both the replay lookup and clock can also be called before the write transaction.
    Task<TripReplay?> FindReplayAsync(TripRequest request, CancellationToken ct);
    Task<TripReplay?> ReserveAsync(TripRequest request, CancellationToken ct);
    Task CompleteAsync(TripRequest request, Trip response, CancellationToken ct);
    Task AppendAsync(IntegrationEvent<TripChanged> message, CancellationToken ct);
    Task<DateTimeOffset> UtcNowAsync(CancellationToken ct);
}

public sealed class TripEvents(ITripsCommandScope scope)
{
    public async Task AppendAsync(Trip trip, string type, CancellationToken ct)
    {
        var commandId = Guid.CreateVersion7();
        await scope.AppendAsync(new(Guid.CreateVersion7(), type, IntegrationEvent<TripChanged>.CurrentSchemaVersion,
            trip.Id, trip.Version, await scope.UtcNowAsync(ct), commandId, commandId,
            new(trip.Id, trip.VehicleId, trip.DriverId, trip.State, trip.Plan?.Version ?? 0)), ct);
    }
}
