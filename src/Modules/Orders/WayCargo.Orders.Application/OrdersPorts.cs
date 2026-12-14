using System.Collections.Immutable;
using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Contracts.V2;
using WayCargo.Orders.Domain;

namespace WayCargo.Orders.Application;

public sealed record OrdersSettings
{
    public TimeSpan ApplicationLifetime { get; init; } = TimeSpan.FromHours(2);
    public int BatchSize { get; init; } = 100;
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(30);
}

// Deliberately excludes the internal route, precise addresses and eligibility documents.
public sealed record PrimaryCargoOffer(Guid VehicleId, DateTimeOffset Departure, DateTimeOffset LatestEnd,
    DateTimeOffset PickupArrival, DateTimeOffset DeliveryDeparture);

public sealed record ApplicationView(Guid Id, long Version, ApplicationState State, Guid CargoId, Guid? TripId,
    Guid DriverId, Guid ShipperId, Money Price, Window Pickup, Window Delivery, DateTimeOffset ExpiresAt,
    Guid? OrderId, string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PrimaryCargoOffer? Primary = null)
{
    public static ApplicationView From(ApplicationRecord item)
    {
        var terms = item.Terms;
        var primary = item.Primary is { } calculation
            ? new PrimaryCargoOffer(terms.VehicleId, calculation.Request.Departure, calculation.Request.LatestEnd,
                calculation.ProposedRoute.Stops[1].Arrival, calculation.ProposedRoute.Stops[2].Departure)
            : null;
        return new(item.Id, item.Version, item.State, terms.CargoId, item.TripId, terms.DriverId, terms.ShipperId,
            terms.Price, terms.Pickup, terms.Delivery, item.ExpiresAt, item.OrderId, item.Reason, primary);
    }
}

public sealed record OrdersReply(ApplicationView? Application = null, OrderAccessSnapshot? Order = null, Error? Error = null);
public sealed record OrdersRequest(Guid ActorId, string Operation, string Key, string Hash);
public sealed record OrdersReplay(string Hash, OrdersReply? Response);
public sealed record ApplicationPage(ImmutableArray<ApplicationView> Items, Guid? NextId);
public interface IOrdersScope
{
    Guid CorrelationId { get; }
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct);
    Task<DateTimeOffset> UtcNowAsync(CancellationToken ct);
    Task<OrdersReplay?> FindAsync(OrdersRequest key, CancellationToken ct);
    Task<OrdersReplay?> ReserveAsync(OrdersRequest key, CancellationToken ct);
    Task CompleteAsync(OrdersRequest key, OrdersReply reply, CancellationToken ct);
    Task AppendAsync<T>(IntegrationEvent<T> message, CancellationToken ct) where T : IIntegrationEventPayload;
}

public interface IOrdersFingerprint { string Hash<T>(T value); }

public interface IOrdersStore
{
    Task<ApplicationRecord?> GetAsync(Guid id, ReadMode mode, CancellationToken ct);
    Task<ImmutableArray<ApplicationRecord>> LockCargoAsync(Guid cargoId, CancellationToken ct);
    Task<ApplicationRecord?> FindPendingForTripAsync(Guid tripId, CancellationToken ct);
    // Includes expired competitors on a different cargo; no parent locks are taken afterwards.
    Task<ImmutableArray<ApplicationRecord>> LockSubmissionAsync(Guid cargoId, Guid? tripId, CancellationToken ct);
    Task SaveAsync(ApplicationRecord application, long? expectedVersion, Guid? actorId, DateTimeOffset now, CancellationToken ct);
    Task InsertOrderAsync(OrderRecord order, Guid actorId, CancellationToken ct);
    Task<ImmutableArray<ApplicationRecord>> ListAsync(Guid actorId, Guid? cargoId, Guid? after, int limit, CancellationToken ct);
    Task<ImmutableArray<Guid>> DueAsync(int limit, CancellationToken ct);
}

public sealed class OrdersEvents(IOrdersScope scope)
{
    public Task ApplicationAsync(ApplicationRecord item, DateTimeOffset now, CancellationToken ct)
    {
        var terms = item.Terms;
        var correlation = scope.CorrelationId;
        var status = item.State == ApplicationState.Pending ? "submitted" : item.State.ToString().ToLowerInvariant();
        if (item.State == ApplicationState.Approved)
            return scope.AppendAsync(new IntegrationEvent<ApplicationApproved>(Guid.CreateVersion7(),
                OrdersEventTypes.ApplicationApproved, 1, item.Id, item.Version, now, correlation, correlation,
                new(item.Id, terms.CargoId, item.TripId!.Value, terms.DriverId, terms.ShipperId, item.State,
                    item.ExpiresAt, item.OrderId!.Value)), ct);
        if (item.Primary is not null)
            return scope.AppendAsync(new IntegrationEvent<PrimaryApplicationChanged>(Guid.CreateVersion7(),
                $"application.{status}.v2", 1, item.Id, item.Version, now, correlation, correlation,
                new(item.Id, terms.CargoId, terms.DriverId, terms.ShipperId, item.State, item.ExpiresAt, item.Reason)), ct);
        return scope.AppendAsync(new IntegrationEvent<ApplicationChanged>(Guid.CreateVersion7(),
            $"application.{status}.v1",
            1, item.Id, item.Version, now, correlation, correlation,
            new(item.Id, terms.CargoId, item.TripId!.Value, terms.DriverId, terms.ShipperId, item.State, item.ExpiresAt,
                ReasonCode: item.Reason)), ct);
    }

    public Task ConfirmedAsync(OrderRecord order, CancellationToken ct) => OrderAsync(order, ct);

    public Task OrderAsync(OrderRecord order, CancellationToken ct)
    {
        var correlation = scope.CorrelationId;
        var type = order.State switch
        {
            OrderState.Confirmed => OrdersEventTypes.OrderConfirmed,
            OrderState.Loaded => OrdersEventTypes.OrderLoaded,
            OrderState.InTransit => OrdersEventTypes.OrderInTransit,
            OrderState.Delivered => OrdersEventTypes.OrderDelivered,
            OrderState.Closed => OrdersEventTypes.OrderClosed,
            OrderState.Cancelled => OrdersEventTypes.OrderCancelled,
            _ => throw new ArgumentOutOfRangeException(nameof(order))
        };
        var reason = order.State == OrderState.Cancelled ? "CancelledByParticipant" : order.Reason;
        return scope.AppendAsync(new IntegrationEvent<OrderChanged>(Guid.CreateVersion7(), type,
            1, order.Id, order.Version, order.UpdatedAt, correlation, correlation,
            new(order.Id, order.ApplicationId, order.CargoId, order.TripId, order.DriverId, order.ShipperId, order.State, reason)), ct);
    }
}
