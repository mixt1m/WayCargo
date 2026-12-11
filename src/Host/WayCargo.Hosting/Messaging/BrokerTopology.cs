using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Hosting.Projections;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Hosting.Messaging;

public static class BrokerTopology
{
    public static async Task DeclareAsync(RabbitMqConsumer broker, string notifications,
        IReadOnlyList<string> notificationBindings, CancellationToken ct)
    {
        await broker.DeclareAsync(ProjectionDelivery.Consumer, ProjectionDelivery.Bindings, ct);
        await broker.DeclareAsync(notifications, notificationBindings, ct);
        await broker.DeclareAsync(MatchingCommands, MatchingCommandBindings, ct);
        await broker.DeclareAsync(MatchingCargo, MatchingCargoBindings, ct);
        await broker.DeclareAsync(TrackingAccess, TrackingAccessBindings, ct);
    }

    public const string MatchingCommands = "matching-commands-v1";
    public const string MatchingCargo = "matching-cargo-v1";
    public const string TrackingAccess = "tracking-access-v1";

    // These events have no consumer in v1. They are still published and retained in PostgreSQL.
    // Tracking binds the distinct terminal trip events.
    internal static bool RequiresSubscriber(string routingKey) => routingKey is not (
        FleetEventTypes.Revised or TripsEventTypes.Planned or TripsEventTypes.PlanChanged or TripsEventTypes.Activated);

    public static IReadOnlyList<string> MatchingCommandBindings { get; } =
        Array.AsReadOnly(new[] { ComputeMatching.RoutingKey });

    public static IReadOnlyList<string> MatchingCargoBindings { get; } = Array.AsReadOnly(new[]
    {
        CargoEventTypes.Published, CargoEventTypes.Revised, CargoEventTypes.Assigned, CargoEventTypes.Republished,
        CargoEventTypes.Completed, CargoEventTypes.Cancelled, CargoEventTypes.Expired
    });

    public static IReadOnlyList<string> TrackingAccessBindings { get; } = Array.AsReadOnly(new[]
    {
        OrdersEventTypes.OrderClosed, OrdersEventTypes.OrderCancelled,
        TripsEventTypes.Completed, TripsEventTypes.Cancelled, IdentityEventTypes.Suspended
    });
}
