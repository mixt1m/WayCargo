using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Application;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Fleet.Infrastructure;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Fleet.Tests;

internal sealed class FleetTestState
{
    public Guid Driver { get; } = Guid.CreateVersion7();
    public Guid OtherDriver { get; } = Guid.CreateVersion7();
    public Guid Shipper { get; } = Guid.CreateVersion7();
    public ConcurrentDictionary<(Guid, string, string), FleetReplay> Replays { get; } = new();
    public ConcurrentQueue<IntegrationEvent<VehicleRevised>> Events { get; } = new();
    public Guid? CommittedVehicle { get; set; }
    public Guid? EligibleVehicle { get; set; }
    public bool FailOutbox { get; set; }
    public TaskCompletionSource? LockReadStarted { get; set; }
}

internal sealed class FleetTestScope(NpgsqlDataSource dataSource, FleetTestState state)
    : IFleetCommandScope, IFleetPostgresScope
{
    private IntegrationEvent<VehicleRevised>? _event;
    private (FleetRequestKey Key, VehicleSpecSnapshot Response)? _completion;
    public DbTransaction? CurrentTransaction { get; internal set; }

    public async Task<Result<VehicleSpecSnapshot>> ExecuteAsync(
        Func<CancellationToken, Task<Result<VehicleSpecSnapshot>>> command, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        CurrentTransaction = transaction;
        try
        {
            var result = await command(ct);
            if (result.IsSuccess)
            {
                await transaction.CommitAsync(ct);
                if (_event is not null)
                {
                    state.Events.Enqueue(_event);
                }

                if (_completion is { } completed)
                {
                    var (key, response) = completed;
                    state.Replays[(key.ActorId, key.Operation, key.Key)] = new(key.RequestHash, response);
                }
            }

            return result;
        }
        finally
        {
            CurrentTransaction = null;
            _event = null;
            _completion = null;
        }
    }

    public Task<FleetReplay?> ReserveAsync(FleetRequestKey request, CancellationToken ct) =>
        Task.FromResult(state.Replays.GetValueOrDefault((request.ActorId, request.Operation, request.Key)));

    public Task CompleteAsync(FleetRequestKey request, VehicleSpecSnapshot response, CancellationToken ct)
    {
        _completion = (request, response);
        return Task.CompletedTask;
    }

    public Task AppendAsync(IntegrationEvent<VehicleRevised> revision, CancellationToken ct)
    {
        if (state.FailOutbox)
        {
            throw new InvalidOperationException("Synthetic outbox error.");
        }

        Assert.NotNull(CurrentTransaction);
        _event = revision;
        return Task.CompletedTask;
    }
}

internal sealed class FleetTestReaders(FleetTestState state, IFleetPostgresScope scope)
    : IActorReader, IDocumentReader, ITripSnapshotReader
{
    Task<ActorSnapshot?> IActorReader.GetAsync(Guid userId, ReadMode mode, CancellationToken ct)
    {
        if (mode == ReadMode.ForUpdate)
        {
            Assert.NotNull(scope.CurrentTransaction);
            state.LockReadStarted?.TrySetResult();
        }

        return Task.FromResult<ActorSnapshot?>(new(userId, 1, true, true,
            [userId == state.Shipper ? BusinessRole.Shipper : BusinessRole.Driver]));
    }

    public Task<DocumentEligibility?> GetEligibilityAsync(Guid driverId, Guid vehicleId, ReadMode mode,
        CancellationToken ct) => Task.FromResult<DocumentEligibility?>(
        driverId == state.Driver && vehicleId == state.EligibleVehicle
            ? new(Guid.CreateVersion7(), 1, Guid.CreateVersion7(), 1) : null);

    public Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct)
    {
        Assert.NotNull(scope.CurrentTransaction);
        return Task.FromResult(vehicleId == state.CommittedVehicle);
    }

    Task<DocumentSnapshot?> IDocumentReader.GetAsync(Guid documentId, ReadMode mode, CancellationToken ct) =>
        throw new NotSupportedException();

    Task<TripSnapshot?> ITripSnapshotReader.GetAsync(Guid tripId, ReadMode mode, CancellationToken ct) =>
        throw new NotSupportedException();
}

internal sealed record FleetTestActor(Guid? UserId) : ICurrentActor;
