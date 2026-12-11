using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Tracking.Application;

public sealed record TrackingGrant(Guid OrderId, Guid ViewerId, Guid TripId, Guid DriverId, Guid ShipperId, Window Window)
{
    public bool Allows(Guid tripId, GpsPosition position) =>
        TripId == tripId && position.RecordedAt >= Window.Start && position.RecordedAt <= Window.End;
}

public sealed class TrackingAccess(IActorReader actors, ITripSnapshotReader trips, IOrderReadService orders,
    ITrackingAccessPolicy policy)
{
    public async Task RequireDriverAsync(Guid tripId, Guid driverId, CancellationToken ct)
    {
        var actor = await actors.GetAsync(driverId, ReadMode.ForUpdate, ct);
        if (actor is not { Enabled: true, EmailConfirmed: true } || actor.Id != driverId ||
            !actor.Roles.Contains(BusinessRole.Driver))
        {
            throw new ContractFailure(ErrorCodes.Forbidden);
        }

        var trip = await trips.GetAsync(tripId, ReadMode.ForUpdate, ct);
        if (trip is null || trip.Id != tripId || trip.DriverId != driverId)
        {
            throw new ContractFailure(ErrorCodes.NotFound);
        }
        if (trip.State != TripState.Active)
        {
            throw new ContractFailure(ErrorCodes.StateConflict);
        }
    }

    public async Task<TrackingGrant?> GetGrantAsync(Guid orderId, Guid viewerId, CancellationToken ct)
    {
        if (await policy.GetVisibleWindowAsync(orderId, viewerId, ct) is not { } window ||
            window.Start > window.End)
        {
            return null;
        }

        var order = await orders.GetAsync(orderId, ReadMode.Snapshot, ct);
        if (order is null || order.Id != orderId || order.State is OrderState.Closed or OrderState.Cancelled ||
            (viewerId != order.ShipperId && viewerId != order.DriverId))
        {
            return null;
        }

        return new(orderId, viewerId, order.TripId, order.DriverId, order.ShipperId, window);
    }
}
