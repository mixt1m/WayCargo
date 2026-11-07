using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Fleet.Domain;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Fleet.Application;

public sealed record VehicleRequest(string Key, string Hash);
public sealed record CreateVehicle(VehicleSpecification Specification, VehicleRequest Request)
    : ICommand<Result<VehicleSpecSnapshot>>;
public sealed record ReviseVehicle(Guid Id, Func<long, Error?> CheckVersion,
    Func<VehicleSpecification, Result<VehicleSpecification>> ApplyPatch) : ICommand<Result<VehicleSpecSnapshot>>;
public sealed record DeactivateVehicle(Guid Id, Func<long, Error?> CheckVersion, VehicleRequest Request)
    : ICommand<Result<VehicleSpecSnapshot>>;

public sealed class VehicleCommands(ICurrentActor currentActor, IActorReader actors, IVehicleStore vehicles,
    ITripSnapshotReader trips, IFleetCommandScope scope, TimeProvider timeProvider)
    : ICommandHandler<CreateVehicle, Result<VehicleSpecSnapshot>>,
      ICommandHandler<ReviseVehicle, Result<VehicleSpecSnapshot>>,
      ICommandHandler<DeactivateVehicle, Result<VehicleSpecSnapshot>>
{
    public Task<Result<VehicleSpecSnapshot>> HandleAsync(CreateVehicle command, CancellationToken ct) =>
        ExecuteAsync("fleet.create", command.Request, async (ownerId, token) =>
        {
            var snapshot = Vehicle.Create(ownerId, command.Specification.Normalize()).Snapshot;
            await vehicles.InsertAsync(snapshot, token);
            return await RecordRevisionAsync(snapshot, token);
        }, ct, () => Validate(command.Specification));

    public Task<Result<VehicleSpecSnapshot>> HandleAsync(ReviseVehicle command, CancellationToken ct) =>
        ExecuteAsync("fleet.revise", null, (ownerId, token) => ChangeAsync(command.Id, ownerId,
            command.CheckVersion, command.ApplyPatch, token), ct);

    public Task<Result<VehicleSpecSnapshot>> HandleAsync(DeactivateVehicle command, CancellationToken ct) =>
        ExecuteAsync("fleet.deactivate", command.Request, (ownerId, token) => ChangeAsync(command.Id, ownerId,
            command.CheckVersion, null, token), ct);

    private Task<Result<VehicleSpecSnapshot>> ExecuteAsync(string operation, VehicleRequest? request,
        Func<Guid, CancellationToken, Task<Result<VehicleSpecSnapshot>>> change, CancellationToken ct,
        Func<Error?>? validate = null)
    {
        if (currentActor.UserId is not { } ownerId)
        {
            return Task.FromResult(Failure(new(ErrorCodes.Unauthorized)));
        }

        return scope.ExecuteAsync(async token =>
        {
            FleetRequestKey? key = request is null ? null : new(ownerId, operation, request.Key, request.Hash);
            var replay = key is null ? null : await scope.ReserveAsync(key, token);
            var actor = await actors.GetAsync(ownerId, ReadMode.ForUpdate, token);
            if (!FleetAccess.IsDriver(actor, ownerId))
            {
                return Failure(new(ErrorCodes.Forbidden));
            }

            if (validate?.Invoke() is { } validation)
            {
                return Failure(validation);
            }

            if (replay is not null)
            {
                return replay.RequestHash == key!.RequestHash
                    ? Result<VehicleSpecSnapshot>.Success(replay.Response)
                    : Failure(new(ErrorCodes.StateConflict));
            }

            var result = await change(ownerId, token);
            if (key is not null && result.IsSuccess)
            {
                await scope.CompleteAsync(key, result.Value, token);
            }

            return result;
        }, ct);
    }

    private async Task<Result<VehicleSpecSnapshot>> ChangeAsync(Guid id, Guid ownerId,
        Func<long, Error?> checkVersion, Func<VehicleSpecification, Result<VehicleSpecification>>? applyPatch,
        CancellationToken ct)
    {
        var existing = await vehicles.GetAsync(id, ReadMode.ForUpdate, ct);
        if (existing is null || existing.DriverId != ownerId)
        {
            return Failure(new(ErrorCodes.NotFound, id));
        }

        if (checkVersion(existing.Version) is { } precondition)
        {
            return Failure(precondition);
        }

        if (!existing.Active)
        {
            return Failure(new(ErrorCodes.StateConflict, id));
        }

        var vehicle = Vehicle.Restore(existing);
        VehicleSpecification? next = null;
        if (applyPatch is not null)
        {
            var change = applyPatch(VehicleSpecification.FromSnapshot(existing));
            if (!change.IsSuccess)
            {
                return Failure(change.Error);
            }

            if (Validate(change.Value) is { } validation)
            {
                return Failure(validation);
            }

            next = change.Value.Normalize();
            if (!vehicle.WouldRevise(next))
            {
                return Result<VehicleSpecSnapshot>.Success(existing);
            }
        }

        // Assignment and Fleet changes serialize on this same Fleet root lock.
        if (await trips.HasCommitmentsAsync(existing.Id, ct) || existing.Version == long.MaxValue)
        {
            return Failure(new(ErrorCodes.StateConflict, id));
        }

        if (next is null)
        {
            vehicle.Deactivate();
        }
        else
        {
            vehicle.Revise(next);
        }

        await vehicles.UpdateAsync(vehicle.Snapshot, existing.Version, ct);
        return await RecordRevisionAsync(vehicle.Snapshot, ct);
    }

    private async Task<Result<VehicleSpecSnapshot>> RecordRevisionAsync(VehicleSpecSnapshot snapshot, CancellationToken ct)
    {
        var commandId = Guid.CreateVersion7();
        await scope.AppendAsync(new(Guid.CreateVersion7(), FleetEventTypes.Revised,
            IntegrationEvent<VehicleRevised>.CurrentSchemaVersion, snapshot.Id, snapshot.Version,
            timeProvider.GetUtcNow(), commandId, commandId, new(snapshot.Id, snapshot.DriverId)), ct);
        return Result<VehicleSpecSnapshot>.Success(snapshot);
    }

    private static Error? Validate(VehicleSpecification spec)
    {
        var validation = new VehicleSpecificationValidator().Validate(spec);
        return validation.IsValid ? null : new(ErrorCodes.InvalidInput, Errors: validation.Errors
            .GroupBy(error => error.PropertyName)
            .ToImmutableDictionary(group => group.Key, group => group.Select(error => error.ErrorMessage).ToImmutableArray()));
    }

    private static Result<VehicleSpecSnapshot> Failure(Error error) => Result<VehicleSpecSnapshot>.Failure(error);
}
