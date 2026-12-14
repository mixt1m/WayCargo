using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Application;

public enum TripAction { Create, Edit, Plan, Activate, Replan, Finish, Cancel, CompleteStop, ChangeSearchRadius, FinishEarly }

public sealed record TripCommand(TripAction Action, Guid? Id, string? Key, string? VersionHeader,
    Func<long, Error?> CheckVersion, TripInput? Input = null, OperationalBase? Base = null, Guid? StopId = null,
    int? SearchRadiusKm = null)
    : ICommand<Trip>;

public sealed class TripCommands(ICurrentActor currentActor, IActorReader actors, IVehicleReadService vehicles,
    IDocumentReader documents, ITripStore store, ITripsCommandScope scope, TripPlanner planner, TripEvents events,
    ITripFingerprint fingerprint, ITripOrderStatusReader orders)
    : ICommandHandler<TripCommand, Trip>
{
    public async Task<Trip> HandleAsync(TripCommand command, CancellationToken ct)
    {
        var driver = await TripQueries.DriverAsync(currentActor, actors, ReadMode.Snapshot, ct);
        var request = command.Key is null ? null : new TripRequest(driver, $"trips.{command.Action}", command.Key,
            RequestHash(command));
        if (request is not null && await scope.FindReplayAsync(request, ct) is { } previous)
        {
            return Replay(previous, request);
        }

        var current = command.Id is { } id ? await TripQueries.OwnedAsync(store, id, driver, ReadMode.Snapshot, ct) : null;
        if (current is not null)
        {
            try
            {
                CheckVersion(command, current);
            }
            catch (ContractFailure) when (request is not null)
            {
                if (await scope.FindReplayAsync(request, ct) is { } committed)
                {
                    return Replay(committed, request);
                }

                throw;
            }
        }

        var edited = command.Action switch
        {
            TripAction.Create => Trip.Create(driver, command.Input ?? throw new ContractFailure(ErrorCodes.InvalidInput)),
            TripAction.Edit => current!.Edit(command.Input ?? throw new ContractFailure(ErrorCodes.InvalidInput)),
            TripAction.ChangeSearchRadius => current!.ChangeSearchRadius(
                command.SearchRadiusKm ?? throw new ContractFailure(ErrorCodes.InvalidInput)),
            _ => current!
        };
        bool editItinerary = command.Action == TripAction.Edit && !current!.HasSameItinerary(edited.Input);
        bool editPlan = editItinerary && edited.State is TripState.Planned or TripState.Active;
        bool calculate = command.Action is TripAction.Plan or TripAction.Replan || editPlan;
        bool protectActive = edited.State == TripState.Active && (editPlan ||
            command.Action == TripAction.Replan && edited.PrimaryOrderId is null &&
                (edited.HasMovedFinish || edited.HasOriginalFinishStop));
        bool needsVehicle = calculate || editItinerary || command.Action is TripAction.Create or TripAction.Activate;
        VehicleSpecSnapshot? vehicle = null;
        RoutePlanSnapshot? plan = null;
        int protectedPrefix = 0;
        var planningTrip = edited;
        if (calculate)
        {
            edited.Require(command.Action == TripAction.Plan ? edited.State == TripState.Draft :
                edited.State is TripState.Planned or TripState.Active);
            if (command.Base is not null)
            {
                planningTrip = edited.UpdateBase(command.Base, await scope.UtcNowAsync(ct));
            }

            vehicle = await OwnVehicleAsync(edited.VehicleId, driver, ReadMode.Snapshot, ct);
            bool preserveVehicleVersion = !edited.Commitments.IsEmpty || editPlan && edited.State == TripState.Active;
            edited.Require(!preserveVehicleVersion || edited.VehicleVersion == vehicle.Version);
            await RequireEligibilityAsync(driver, vehicle.Id, ReadMode.Snapshot, ct);
            var stops = editPlan ? TripPlanEdit.Stops(current!, edited) : planningTrip.Plan is { } existing
                ? [.. existing.Stops.Select(stop => stop.Stop)]
                : planningTrip.Input.Stops.Select(stop => new Stop(stop.Id!.Value, stop.Kind, StopState.Pending,
                    null, null, stop.Visit, null)).ToImmutableArray();
            stops = planningTrip.RestoreOriginalFinish(stops);
            if (protectActive)
            {
                var now = await scope.UtcNowAsync(ct);
                protectedPrefix = TripPlanEdit.ProtectedPrefix(current!, edited, now);
                plan = await planner.EditActiveAsync(planningTrip, vehicle, stops, protectedPrefix, now, ct);
            }
            else
            {
                plan = await planner.BuildAsync(planningTrip, vehicle, stops, ct);
            }
            if ((editPlan || edited.HasMovedFinish || edited.HasOriginalFinishStop) &&
                plan.Route.Territory == Territory.ForeignDetected)
                throw new ContractFailure(ErrorCodes.NoRoute, edited.Id);
            plan = plan with { Capacity = TripPlanner.Capacity(plan, vehicle, edited.Commitments) };
        }

        return await scope.ExecuteAsync(async token =>
        {
            var replay = request is null ? null : await scope.ReserveAsync(request, token);
            await TripQueries.DriverAsync(currentActor, actors, ReadMode.ForUpdate, token);
            if (replay is not null)
            {
                return Replay(replay, request!);
            }

            var lockedVehicle = needsVehicle
                ? await OwnVehicleAsync(edited.VehicleId, driver, ReadMode.ForUpdate, token) : null;
            var locked = current is null ? null :
                await TripQueries.OwnedAsync(store, current.Id, driver, ReadMode.ForUpdate, token);
            if (locked is not null)
            {
                CheckVersion(command, locked);
                if (locked.Version != current!.Version)
                {
                    throw new ContractFailure(ErrorCodes.PreconditionFailed, locked.Id);
                }
            }

            if (vehicle is not null && lockedVehicle!.Version != vehicle.Version)
            {
                throw new ContractFailure(ErrorCodes.StaleVersion, edited.VehicleId);
            }

            if (calculate || command.Action == TripAction.Activate)
            {
                await RequireEligibilityAsync(driver, edited.VehicleId, ReadMode.ForUpdate, token);
            }

            var now = await scope.UtcNowAsync(token);
            if (protectActive)
            {
                var prefix = TripPlanEdit.ProtectedPrefix(locked!, edited, now);
                edited.Require(prefix <= protectedPrefix);
            }
            var updated = command.Action switch
            {
                TripAction.Edit when editPlan => edited with { Plan = plan, VehicleVersion = lockedVehicle!.Version },
                TripAction.Create or TripAction.Edit or TripAction.ChangeSearchRadius => edited,
                TripAction.Plan => edited.WithPlan(plan!, lockedVehicle!.Version),
                TripAction.Replan when edited.State == TripState.Active =>
                    (command.Base is null ? edited.Next() : edited.UpdateBase(command.Base, now)) with
                    { Plan = plan, VehicleVersion = lockedVehicle!.Version },
                TripAction.Replan => edited.Next() with { Plan = plan, VehicleVersion = lockedVehicle!.Version },
                TripAction.Activate => edited.Activate(now, lockedVehicle!.Version),
                TripAction.Finish => locked!.Finish(now),
                TripAction.FinishEarly => locked!.FinishEarly(now),
                TripAction.Cancel => edited.Cancel(),
                TripAction.CompleteStop => edited.Complete(command.StopId!.Value, null, null, now),
                _ => throw new InvalidOperationException()
            };
            if (command.Action == TripAction.FinishEarly && await orders.HasOutstandingOrdersAsync(updated.Id, token))
                throw new ContractFailure(ErrorCodes.TripOrdersOutstanding, updated.Id);

            if (calculate)
            {
                updated = updated with { AppliedProfile = TripPlanner.Profile(lockedVehicle!) };
            }

            if (updated.Version != locked?.Version)
            {
                await store.SaveAsync(updated, locked?.Version, token);
            }

            var eventType = command.Action switch
            {
                TripAction.ChangeSearchRadius when updated.Version != locked!.Version => TripsEventTypes.SearchRadiusChanged,
                TripAction.Plan => TripsEventTypes.Planned,
                TripAction.Activate => TripsEventTypes.Activated,
                TripAction.Finish or TripAction.FinishEarly => TripsEventTypes.Completed,
                TripAction.Cancel => TripsEventTypes.Cancelled,
                TripAction.Replan or TripAction.CompleteStop => TripsEventTypes.PlanChanged,
                TripAction.Edit when !editItinerary && updated.Version != locked!.Version &&
                    updated.Input.SearchRadiusKm != locked.Input.SearchRadiusKm &&
                    updated.Input.MaxExtraMeters == locked.Input.MaxExtraMeters &&
                    updated.Input.MaxExtraSeconds == locked.Input.MaxExtraSeconds &&
                    updated.Input.FrozenHorizonSeconds == locked.Input.FrozenHorizonSeconds &&
                    updated.Input.FinishMode == locked.Input.FinishMode &&
                    updated.Input.MaxFinishDistanceKm == locked.Input.MaxFinishDistanceKm &&
                    updated.Input.Costs == locked.Input.Costs =>
                    TripsEventTypes.SearchRadiusChanged,
                TripAction.Edit when updated.Version != locked!.Version => TripsEventTypes.PlanChanged,
                _ => null
            };
            if (eventType is not null)
            {
                await events.AppendAsync(updated, eventType, token);
            }

            if (request is not null)
            {
                await scope.CompleteAsync(request, updated, token);
            }

            return updated;
        }, ct);
    }

    private string RequestHash(TripCommand command)
    {
        if (command.Action == TripAction.ChangeSearchRadius)
        {
            return fingerprint.Sha256(new { command.Id, command.VersionHeader, command.SearchRadiusKm });
        }

        // Keep the original fingerprint for retries of pre-R01 create requests.
        if (command.Action == TripAction.Create &&
            command.Input is { HasSearchRadius: false, FinishMode: null, MaxFinishDistanceKm: null } input)
        {
            return fingerprint.Sha256(new
            {
                command.Id, command.VersionHeader,
                Input = new
                {
                    input.VehicleId, input.Departure, input.LatestEnd, input.Stops, input.Unavailable,
                    input.MaxExtraMeters, input.MaxExtraSeconds, input.FrozenHorizonSeconds, input.Costs
                },
                command.Base, command.StopId
            });
        }

        return fingerprint.Sha256(new { command.Id, command.VersionHeader, command.Input, command.Base, command.StopId });
    }

    private async Task<VehicleSpecSnapshot> OwnVehicleAsync(Guid id, Guid driver, ReadMode mode, CancellationToken ct)
    {
        var vehicle = await vehicles.GetAsync(id, mode, ct);
        return vehicle switch
        {
            null => throw new ContractFailure(ErrorCodes.NotFound, id),
            { DriverId: var owner } when owner != driver => throw new ContractFailure(ErrorCodes.NotFound, id),
            { Active: false } => throw new ContractFailure(ErrorCodes.StateConflict, id),
            _ => vehicle
        };
    }

    private async Task RequireEligibilityAsync(Guid driver, Guid vehicle, ReadMode mode, CancellationToken ct)
    {
        if (await documents.GetEligibilityAsync(driver, vehicle, mode, ct) is null)
        {
            throw new ContractFailure(ErrorCodes.Forbidden, vehicle);
        }
    }

    private static Trip Replay(TripReplay replay, TripRequest request) =>
        replay.Hash == request.Hash ? replay.Response : throw new ContractFailure(ErrorCodes.StateConflict);

    private static void CheckVersion(TripCommand command, Trip trip)
    {
        if (command.CheckVersion(trip.Version) is { } error)
        {
            throw new ContractFailure(error.Code, trip.Id);
        }
    }
}
