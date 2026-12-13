using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Orders.Domain;

public sealed record OrderRecord(Guid Id, long Version, Guid ApplicationId, Guid CargoId, Guid TripId,
    Guid VehicleId, Guid DriverId, Guid ShipperId, Money Price, OrderState State,
    DateTimeOffset ConfirmedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeliveredAt = null,
    DateTimeOffset? EndedAt = null, Guid? EvidenceId = null, bool HasOpenDispute = false, string? Reason = null)
{
    public OrderAccessSnapshot Access() => new(Id, Version, CargoId, TripId, VehicleId, DriverId,
        ShipperId, State, ConfirmedAt, EndedAt);
}

public static class Order
{
    public static OrderRecord Confirm(Guid id, ApplicationRecord approved, DateTimeOffset now)
    {
        if (id == Guid.Empty || approved.State != ApplicationState.Approved || approved.OrderId != id ||
            approved.TripId is not { } tripId || tripId == Guid.Empty)
            throw new ContractFailure(ErrorCodes.StateConflict, approved.Id);
        var terms = approved.Terms;
        return new(id, 1, approved.Id, terms.CargoId, tripId, terms.VehicleId,
            terms.DriverId, terms.ShipperId, terms.Price, OrderState.Confirmed,
            now.ToUniversalTime(), now.ToUniversalTime());
    }

    public static OrderRecord Move(OrderRecord current, OrderState target, DateTimeOffset now,
        string? reason = null, Guid? evidenceId = null, bool automatic = false)
    {
        bool allowed = (current.State, target) switch
        {
            (OrderState.Confirmed, OrderState.Loaded) => true,
            (OrderState.Loaded, OrderState.InTransit) => true,
            (OrderState.InTransit, OrderState.Delivered) => evidenceId is { } id && id != Guid.Empty,
            (OrderState.Delivered, OrderState.Closed) => !current.HasOpenDispute &&
                (!automatic || current.DeliveredAt is { } delivered && now >= delivered.AddHours(72)),
            (OrderState.Confirmed, OrderState.Cancelled) => !string.IsNullOrWhiteSpace(reason) && reason.Length <= 1000,
            _ => false
        };
        if (!allowed || now < current.UpdatedAt || automatic && target != OrderState.Closed)
            throw new ContractFailure(ErrorCodes.StateConflict, current.Id);
        return current with
        {
            Version = checked(current.Version + 1), State = target, UpdatedAt = now.ToUniversalTime(), Reason = reason,
            DeliveredAt = target == OrderState.Delivered ? now.ToUniversalTime() : current.DeliveredAt,
            EvidenceId = target == OrderState.Delivered ? evidenceId : current.EvidenceId,
            EndedAt = target is OrderState.Closed or OrderState.Cancelled ? now.ToUniversalTime() : null
        };
    }

    public static OrderRecord SetDispute(OrderRecord current, long expectedVersion, bool isOpen, DateTimeOffset now)
    {
        if (current.Version != expectedVersion) throw new ContractFailure(ErrorCodes.StaleVersion, current.Id);
        if (current.State is OrderState.Closed or OrderState.Cancelled || current.HasOpenDispute == isOpen || now < current.UpdatedAt)
            throw new ContractFailure(ErrorCodes.StateConflict, current.Id);
        return current with { Version = checked(current.Version + 1), HasOpenDispute = isOpen, UpdatedAt = now.ToUniversalTime() };
    }
}
