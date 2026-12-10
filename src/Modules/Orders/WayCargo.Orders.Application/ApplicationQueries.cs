using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Identity.Contracts.V1;

namespace WayCargo.Orders.Application;

public sealed class ApplicationQueries(ICurrentActor current, IActorReader actors, IOrdersStore store, ICargoReadService cargo)
{
    public async Task<ApplicationView> GetAsync(Guid id, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        var item = await store.GetAsync(id, ReadMode.Snapshot, ct);
        if (item is null || !(item.Submitted.Terms.DriverId == actor.Id && actor.Roles.Contains(BusinessRole.Driver) ||
            item.Submitted.Terms.ShipperId == actor.Id && actor.Roles.Contains(BusinessRole.Shipper)))
            throw new ContractFailure(ErrorCodes.NotFound, id);
        return ApplicationView.From(item);
    }

    public async Task<ApplicationPage> ListAsync(Guid? cargoId, Guid? after, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new ContractFailure(ErrorCodes.InvalidInput);
        var actor = await ActorAsync(ct);
        if (!actor.Roles.Contains(cargoId is null ? BusinessRole.Driver : BusinessRole.Shipper))
            throw new ContractFailure(ErrorCodes.Forbidden);
        if (cargoId is { } id && (await cargo.GetAsync(id, ReadMode.Snapshot, ct))?.ShipperId != actor.Id)
            throw new ContractFailure(ErrorCodes.NotFound, id);
        var items = await store.ListAsync(actor.Id, cargoId, after, limit + 1, ct);
        return new([.. items.Take(limit).Select(ApplicationView.From)], items.Length > limit ? items[limit - 1].Id : null);
    }

    private async Task<ActorSnapshot> ActorAsync(CancellationToken ct)
    {
        if (current.UserId is not { } id) throw new ContractFailure(ErrorCodes.Unauthorized);
        var actor = await actors.GetAsync(id, ReadMode.Snapshot, ct);
        if (actor is null || !actor.Enabled) throw new ContractFailure(ErrorCodes.AccountSuspended);
        if (!actor.EmailConfirmed) throw new ContractFailure(ErrorCodes.EmailNotConfirmed);
        return actor;
    }
}
