using System.Data.Common;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Matching.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Fleet.Application;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Fleet.Infrastructure;
using WayCargo.Trips.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;
using WayCargo.Trips.Infrastructure;

namespace WayCargo.Hosting;

internal sealed class FleetCommandScope(PostgresUnitOfWork unitOfWork, PostgresIdempotencyStore keys,
    PostgresOutbox outbox) : IFleetCommandScope, IFleetPostgresScope
{
    public DbTransaction? CurrentTransaction => unitOfWork.CurrentTransaction;

    public Task<Result<VehicleSpecSnapshot>> ExecuteAsync(
        Func<CancellationToken, Task<Result<VehicleSpecSnapshot>>> command, CancellationToken ct) =>
        unitOfWork.ExecuteAsync(command, static result => result.IsSuccess, ct);

    public async Task<FleetReplay?> ReserveAsync(FleetRequestKey request, CancellationToken ct) =>
        await keys.ReserveAsync<VehicleSpecSnapshot>(Key(request), ct) is { } replay
            ? new(replay.RequestHash, replay.Response ?? throw new ContractFailure(ErrorCodes.StateConflict)) : null;

    public Task CompleteAsync(FleetRequestKey request, VehicleSpecSnapshot response, CancellationToken ct) =>
        keys.CompleteAsync(Key(request), response, ct);

    public Task AppendAsync(IntegrationEvent<VehicleRevised> revision, CancellationToken ct) =>
        outbox.AppendAsync(revision, ct);

    private static IdempotencyKey Key(FleetRequestKey request) =>
        new(request.ActorId, request.Operation, request.Key, request.RequestHash);
}

internal sealed class TripsCommandScope(PostgresUnitOfWork unitOfWork, PostgresIdempotencyStore keys,
    PostgresOutbox outbox) : ITripsCommandScope, ITripsPostgresScope
{
    public DbTransaction? CurrentTransaction => unitOfWork.CurrentTransaction;

    public Task<Trip> ExecuteAsync(Func<CancellationToken, Task<Trip>> command, CancellationToken ct) =>
        unitOfWork.ExecuteAsync(command, ct);

    public async Task<TripReplay?> FindReplayAsync(TripRequest request, CancellationToken ct) =>
        await keys.FindAsync<Trip>(Key(request), ct) is { } replay
            ? new(replay.RequestHash, replay.Response ?? throw new ContractFailure(ErrorCodes.StateConflict)) : null;

    public async Task<TripReplay?> ReserveAsync(TripRequest request, CancellationToken ct) =>
        await keys.ReserveAsync<Trip>(Key(request), ct) is { } replay
            ? new(replay.RequestHash, replay.Response ?? throw new ContractFailure(ErrorCodes.StateConflict)) : null;

    public Task CompleteAsync(TripRequest request, Trip response, CancellationToken ct) =>
        keys.CompleteAsync(Key(request), response, ct);

    public Task AppendAsync(IntegrationEvent<TripChanged> message, CancellationToken ct) =>
        outbox.AppendAsync(message, ct);

    public Task<DateTimeOffset> UtcNowAsync(CancellationToken ct) => unitOfWork.DatabaseNowAsync(ct);

    private static IdempotencyKey Key(TripRequest request) =>
        new(request.DriverId, request.Operation, request.Key, request.Hash);
}

internal sealed class MatchingOutbox : IMatchingOutbox
{
    public Task AppendAsync(ComputeMatching command, Npgsql.NpgsqlTransaction transaction, CancellationToken ct)
    {
        var message = new OutboxMessage(Guid.CreateVersion7(), ComputeMatching.RoutingKey, command.JobId, null, null,
            System.Text.Json.JsonSerializer.Serialize(command, WireJson.Options));
        return PostgresOutbox.AppendAsync(message, transaction, ct);
    }
}
