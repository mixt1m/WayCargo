using WayCargo.Hosting.Messaging;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Tracking.Presentation;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Api;

internal sealed class TrackingAccessConsumer(RabbitMqConsumer broker, TrackingSubscriptions subscriptions) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        broker.RunResilientAsync(new(BrokerTopology.TrackingAccess, BrokerTopology.TrackingAccessBindings, 1, HandleAsync),
            stoppingToken);

    private Task HandleAsync(ReceivedMessage message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (message.RoutingKey)
        {
            case OrdersEventTypes.OrderClosed or OrdersEventTypes.OrderCancelled:
                subscriptions.Observe(message.ReadEvent<OrderChanged>(static payload => payload.OrderId).Payload);
                break;
            case TripsEventTypes.Completed or TripsEventTypes.Cancelled:
                subscriptions.Observe(message.ReadEvent<TripChanged>(static payload => payload.TripId).Payload);
                break;
            case IdentityEventTypes.Suspended:
                subscriptions.Observe(message.ReadEvent<UserSuspended>(static payload => payload.UserId).Payload);
                break;
            default:
                throw new InvalidDataException("Unsupported Tracking access event.");
        }
        return Task.CompletedTask;
    }
}
