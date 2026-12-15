using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Orders.Application;

public sealed record OrderView(OrderAccessSnapshot Order, Guid ApplicationId, Money Price, DateTimeOffset UpdatedAt,
    DateTimeOffset? DeliveredAt, Guid? EvidenceId, bool HasOpenDispute, string? Reason,
    string? CargoTitle, OrderContact? Contact);

public sealed record AdminOrderView(OrderView Order, AdministrativeContact? Shipper, AdministrativeContact? Driver);

// The other participant, as the viewer sees them. Lists and administrators get none.
public sealed record OrderContact(string DisplayName, string? Phone, string? Email = null);

public sealed class OrderAccess(IOrderStore store, ICurrentActor current, IActorReader actors,
    ITripSnapshotReader trips, IOrdersScope scope, ICargoTitleReader cargo, IContactReader contacts) : IOrderReadService, ITrackingAccessPolicy
{
    internal Guid? ActorId => current.UserId;

    public async Task<OrderAccessSnapshot?> GetAsync(Guid orderId, ReadMode mode, CancellationToken ct) =>
        (await store.ReadOrderAsync(orderId, mode, ct))?.Access();

    public async Task<OrderView> DetailAsync(Guid id, bool administrator, CancellationToken ct)
    {
        var (order, actor) = await RequireVisibleAsync(id, administrator, ct);
        var view = (await ViewsAsync([order], ct))[0];
        Guid? other = IsDriver(order, actor) ? order.ShipperId : IsShipper(order, actor) ? order.DriverId : null;
        if (other is not { } userId || await contacts.GetAsync(userId, ct) is not { } contact) return view;
        bool shareContact = order.State is OrderState.Confirmed or OrderState.Loaded or OrderState.InTransit
            or OrderState.Delivered;
        return view with { Contact = new(contact.DisplayName, shareContact ? contact.Phone : null,
            shareContact ? contact.Email : null) };
    }

    // An administrator sees both contacts, also after the order has ended.
    public async Task<AdminOrderView> DetailForAdministrationAsync(Guid id, CancellationToken ct)
    {
        await RequireAdministratorAsync(ct);
        var order = await store.ReadOrderAsync(id, ReadMode.Snapshot, ct) ?? throw new ContractFailure(ErrorCodes.NotFound, id);
        return new((await ViewsAsync([order], ct))[0],
            AdministrativeContact.From(await contacts.GetAsync(order.ShipperId, ct)),
            AdministrativeContact.From(await contacts.GetAsync(order.DriverId, ct)));
    }

    public async Task<ImmutableArray<OrderView>> ListAsync(Guid? after, int limit, CancellationToken ct)
    {
        var actor = await CurrentAsync(ReadMode.Snapshot, ct);
        var rows = await store.ListOrdersAsync(actor.Id, actor.Roles.Contains(BusinessRole.Driver),
            actor.Roles.Contains(BusinessRole.Shipper), false, after, limit, ct);
        return await ViewsAsync(rows, ct);
    }

    public async Task<ImmutableArray<OrderView>> ListForAdministrationAsync(Guid? after, int limit, CancellationToken ct)
    {
        var actor = await RequireAdministratorAsync(ct);
        var rows = await store.ListOrdersAsync(actor.Id, false, false, true, after, limit, ct);
        return await ViewsAsync(rows, ct);
    }

    private async Task<ActorSnapshot> RequireAdministratorAsync(CancellationToken ct)
    {
        var actor = await CurrentAsync(ReadMode.Snapshot, ct);
        return actor.Roles.Contains(BusinessRole.Administrator) ? actor : throw new ContractFailure(ErrorCodes.Forbidden);
    }

    public async Task<ImmutableArray<OrderHistoryEntry>> HistoryAsync(Guid id, long after, int limit, bool administrator, CancellationToken ct)
    {
        await RequireVisibleAsync(id, administrator, ct);
        var history = await store.HistoryAsync(id, after, limit, ct);
        return [.. history.Select(entry => entry.ActorId is not null && !administrator
            ? entry with { ActorId = null } : entry)];
    }

    private async Task<(OrderRecord Order, ActorSnapshot Actor)> RequireVisibleAsync(Guid id, bool administrator,
        CancellationToken ct)
    {
        var actor = await CurrentAsync(ReadMode.Snapshot, ct);
        var order = await store.ReadOrderAsync(id, ReadMode.Snapshot, ct);
        if (order is null || !(IsDriver(order, actor) || IsShipper(order, actor) ||
            administrator && actor.Roles.Contains(BusinessRole.Administrator)))
            throw new ContractFailure(ErrorCodes.NotFound, id);
        return (order, actor);
    }

    internal async Task<ActorSnapshot> CurrentAsync(ReadMode mode, CancellationToken ct)
    {
        if (current.UserId is not { } id) throw new ContractFailure(ErrorCodes.Unauthorized);
        var actor = await actors.GetAsync(id, mode, ct);
        if (actor is not { Enabled: true } || actor.Id != id) throw new ContractFailure(ErrorCodes.AccountSuspended);
        if (!actor.EmailConfirmed) throw new ContractFailure(ErrorCodes.EmailNotConfirmed);
        return actor;
    }

    internal static bool IsDriver(OrderRecord order, ActorSnapshot actor) =>
        actor.Id == order.DriverId && actor.Roles.Contains(BusinessRole.Driver);
    internal static bool IsShipper(OrderRecord order, ActorSnapshot actor) =>
        actor.Id == order.ShipperId && actor.Roles.Contains(BusinessRole.Shipper);

    public async Task<Window?> GetVisibleWindowAsync(Guid orderId, Guid viewerId, CancellationToken ct)
    {
        var order = await store.ReadOrderAsync(orderId, ReadMode.Snapshot, ct);
        if (order is null || viewerId != order.ShipperId || order.State is OrderState.Closed or OrderState.Cancelled) return null;
        var shipper = await actors.GetAsync(order.ShipperId, ReadMode.Snapshot, ct);
        var driver = await actors.GetAsync(order.DriverId, ReadMode.Snapshot, ct);
        if (shipper is not { Enabled: true, EmailConfirmed: true } || !IsShipper(order, shipper) ||
            driver is not { Enabled: true, EmailConfirmed: true } || !IsDriver(order, driver)) return null;
        TripSnapshot? trip;
        try { trip = await trips.GetAsync(order.TripId, ReadMode.Snapshot, ct); }
        catch (ContractFailure) { return null; }
        if (trip is not { State: TripState.Active } || trip.DriverId != order.DriverId || trip.VehicleId != order.VehicleId) return null;
        var now = await scope.UtcNowAsync(ct);
        // LatestEnd is a planning deadline. An overdue Active trip can still publish live GPS.
        return now > order.ConfirmedAt ? new(order.ConfirmedAt, now) : null;
    }

    private async Task<ImmutableArray<OrderView>> ViewsAsync(ImmutableArray<OrderRecord> orders, CancellationToken ct)
    {
        var titles = await cargo.GetAsync([.. orders.Select(order => order.CargoId).Distinct()], ct);
        return [.. orders.Select(order => new OrderView(order.Access(), order.ApplicationId, order.Price, order.UpdatedAt,
            order.DeliveredAt, order.EvidenceId, order.HasOpenDispute, order.Reason,
            titles.GetValueOrDefault(order.CargoId), null))];
    }
}
