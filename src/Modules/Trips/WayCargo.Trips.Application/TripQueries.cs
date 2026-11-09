using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Application;

public sealed class TripQueries(ICurrentActor currentActor, IActorReader actors, ITripStore store)
{
    public async Task<Trip> GetAsync(Guid id, CancellationToken ct) =>
        await OwnedAsync(store, id, await DriverAsync(currentActor, actors, ReadMode.Snapshot, ct), ReadMode.Snapshot, ct);

    public async Task<ImmutableArray<TripListItem>> ListAsync(Guid? after, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100)
        {
            throw new ContractFailure(ErrorCodes.BadRequest);
        }

        return await store.ListAsync(await DriverAsync(currentActor, actors, ReadMode.Snapshot, ct), after, limit + 1, ct);
    }

    internal static async Task<Guid> DriverAsync(ICurrentActor currentActor, IActorReader actors, ReadMode mode,
        CancellationToken ct)
    {
        var id = currentActor.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);
        var actor = await actors.GetAsync(id, mode, ct);
        if (actor is not { Enabled: true, EmailConfirmed: true } || actor.Id != id ||
            !actor.Roles.Contains(BusinessRole.Driver))
        {
            throw new ContractFailure(ErrorCodes.Forbidden);
        }

        return id;
    }

    internal static async Task<Trip> OwnedAsync(ITripStore store, Guid id, Guid driver, ReadMode mode, CancellationToken ct) =>
        await store.GetAsync(id, mode, ct) is { } trip && trip.DriverId == driver
            ? trip : throw new ContractFailure(ErrorCodes.NotFound, id);
}
