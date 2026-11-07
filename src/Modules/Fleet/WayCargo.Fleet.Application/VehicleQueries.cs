using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;

namespace WayCargo.Fleet.Application;

internal static class FleetAccess
{
    public static bool IsDriver(ActorSnapshot? actor, Guid ownerId) =>
        actor is { Enabled: true, EmailConfirmed: true } && actor.Id == ownerId &&
        actor.Roles.Contains(BusinessRole.Driver);
}

public sealed record VehicleDetails(VehicleSpecSnapshot Vehicle, bool Eligible);
public sealed record VehiclePage(ImmutableArray<VehicleSpecSnapshot> Items, Guid? NextId);

public sealed record GetVehicle(Guid Id) : IQuery<Result<VehicleDetails>>;
public sealed record ListVehicles(Guid? AfterId, int Limit) : IQuery<Result<VehiclePage>>;

public sealed class VehicleQueries(ICurrentActor currentActor, IActorReader actors, IVehicleStore vehicles,
    IDocumentReader documents) : IQueryHandler<GetVehicle, Result<VehicleDetails>>,
    IQueryHandler<ListVehicles, Result<VehiclePage>>
{
    public async Task<Result<VehicleDetails>> HandleAsync(GetVehicle query, CancellationToken ct)
    {
        var access = await ReadOwnerAsync(ct);
        if (!access.IsSuccess)
        {
            return Result<VehicleDetails>.Failure(access.Error);
        }

        var snapshot = await vehicles.GetAsync(query.Id, ReadMode.Snapshot, ct);
        if (snapshot is null || snapshot.DriverId != access.Value)
        {
            return Result<VehicleDetails>.Failure(new(ErrorCodes.NotFound, query.Id));
        }

        bool eligible = snapshot.Active && await documents.GetEligibilityAsync(access.Value, snapshot.Id,
            ReadMode.Snapshot, ct) is not null;
        return Result<VehicleDetails>.Success(new(snapshot, eligible));
    }

    public async Task<Result<VehiclePage>> HandleAsync(ListVehicles query, CancellationToken ct)
    {
        var access = await ReadOwnerAsync(ct);
        if (!access.IsSuccess)
        {
            return Result<VehiclePage>.Failure(access.Error);
        }

        if (query.Limit is < 1 or > 100)
        {
            return Result<VehiclePage>.Failure(new(ErrorCodes.BadRequest));
        }

        var items = await vehicles.ListAsync(access.Value, query.AfterId, query.Limit + 1, ct);
        return Result<VehiclePage>.Success(items.Length > query.Limit
            ? new(items[..query.Limit], items[query.Limit - 1].Id)
            : new(items, null));
    }

    private async Task<Result<Guid>> ReadOwnerAsync(CancellationToken ct)
    {
        if (currentActor.UserId is not { } id)
        {
            return Result<Guid>.Failure(new(ErrorCodes.Unauthorized));
        }

        var actor = await actors.GetAsync(id, ReadMode.Snapshot, ct);
        return FleetAccess.IsDriver(actor, id) ? Result<Guid>.Success(id) : Result<Guid>.Failure(new(ErrorCodes.Forbidden));
    }
}
