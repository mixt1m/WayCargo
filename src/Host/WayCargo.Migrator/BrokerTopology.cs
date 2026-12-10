using WayCargo.Cargo.Contracts.V1;
using WayCargo.Hosting.Messaging;
using WayCargo.Hosting.Projections;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Notifications.Infrastructure;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Migrator;

internal static class BrokerTopology
{
    public static async Task DeclareAsync(RabbitMqConsumer broker, CancellationToken ct)
    {
        await broker.DeclareAsync(ProjectionDelivery.Consumer, ProjectionDelivery.Bindings, ct);
        await broker.DeclareAsync(NotificationDelivery.Consumer, NotificationDelivery.Bindings, ct);
        await broker.DeclareAsync("matching-commands-v1", [ComputeMatching.RoutingKey], ct);
        await broker.DeclareAsync("matching-cargo-v1",
            [CargoEventTypes.Published, CargoEventTypes.Revised, CargoEventTypes.Assigned, CargoEventTypes.Republished,
                CargoEventTypes.Completed, CargoEventTypes.Cancelled, CargoEventTypes.Expired], ct);
        await broker.DeclareAsync("tracking-access-v1",
            [OrdersEventTypes.OrderClosed, OrdersEventTypes.OrderCancelled,
                TripsEventTypes.Completed, TripsEventTypes.Cancelled, IdentityEventTypes.Suspended], ct);
    }
}
