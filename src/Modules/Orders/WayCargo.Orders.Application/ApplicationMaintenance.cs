using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;

namespace WayCargo.Orders.Application;

public sealed class ApplicationMaintenance(IOrdersStore store, IOrdersScope scope, OrdersEvents events,
    ICargoReadService cargo, OrdersSettings settings) : IApplicationInvalidationPort
{
    // Caller owns the Cargo lock and transaction. Do not start a separate transaction here.
    public async Task InvalidateForCargoAsync(Guid cargoId, long newCargoVersion, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        foreach (var item in await store.LockCargoAsync(cargoId, ct))
            if (item.State == ApplicationState.Pending && item.Submitted.Inputs.CargoVersion < newCargoVersion)
                await FinishAsync(item, ApplicationState.Invalidated, reason, null, ct);
    }

    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var ids = await store.DueAsync(settings.BatchSize, ct);
        foreach (var id in ids)
        {
            var hint = await store.GetAsync(id, ReadMode.Snapshot, ct);
            if (hint is null) continue;
            await scope.ExecuteAsync(async token =>
            {
                await cargo.GetAsync(hint.Submitted.Terms.CargoId, ReadMode.ForUpdate, token);
                var item = await store.GetAsync(id, ReadMode.ForUpdate, token);
                if (item is { State: ApplicationState.Pending } && item.ExpiresAt <= await scope.UtcNowAsync(token))
                    await FinishAsync(item, ApplicationState.Expired, ErrorCodes.Expired, null, token);
                return true;
            }, ct);
        }
        return ids.Length;
    }

    public async Task<ApplicationRecord> FinishAsync(ApplicationRecord current, ApplicationState state,
        string? reason, Guid? actorId, CancellationToken ct, Guid? orderId = null)
    {
        var now = await scope.UtcNowAsync(ct);
        var next = TransportApplication.Finish(current, state, now, reason, orderId);
        await store.SaveAsync(next, current.Version, actorId, now, ct);
        await events.ApplicationAsync(next, now, ct);
        return next;
    }
}
