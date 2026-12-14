using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Hosting.Projections;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Hosting.Messaging;

public sealed class BrokerTopology
{
    private readonly (string Name, IReadOnlyList<string> Bindings)[] _queues;
    private readonly ILookup<string, string> _recipients;

    public BrokerTopology(params (string Name, IReadOnlyList<string> Bindings)[] queues)
    {
        _queues = [.. queues];
        _recipients = _queues.SelectMany(queue => queue.Bindings.Distinct(StringComparer.Ordinal)
            .Select(key => (Key: key, queue.Name))).ToLookup(route => route.Key, route => route.Name, StringComparer.Ordinal);
    }

    public static BrokerTopology Platform(string notifications, IReadOnlyList<string> notificationBindings) =>
        new((notifications, notificationBindings), (ProjectionDelivery.Consumer, ProjectionDelivery.Bindings),
            (MatchingCommands, MatchingCommandBindings), (MatchingCargo, MatchingCargoBindings),
            (MatchingInputs, MatchingInputBindings), (TrackingAccess, TrackingAccessBindings),
            (OrdersTripCompletion, OrdersTripCompletionBindings));

    public async Task DeclareAsync(RabbitMqConsumer broker, CancellationToken ct)
    {
        foreach (var queue in _queues)
            await broker.DeclareAsync(queue.Name, queue.Bindings, ct);
    }

    public IEnumerable<string> RequiredRecipients(string routingKey) => _recipients.Contains(routingKey)
        ? _recipients[routingKey]
        : throw new InvalidOperationException("The routing key has no registered recipient.");

    public const string MatchingCommands = "matching-commands-v1";
    public const string MatchingCargo = "matching-cargo-v1";
    public const string MatchingInputs = "matching-inputs-v1";
    public const string TrackingAccess = "tracking-access-v1";
    public const string OrdersTripCompletion = "orders-trip-completion-v1";

    internal static string QueueName(string subscriber) => "waycargo." + subscriber;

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

    public static IReadOnlyList<string> OrdersTripCompletionBindings { get; } =
        Array.AsReadOnly(new[] { TripsEventTypes.Completed });

    public static IReadOnlyList<string> MatchingInputBindings { get; } = Array.AsReadOnly(new[]
    {
        FleetEventTypes.Revised,
        TripsEventTypes.Planned, TripsEventTypes.PlanChanged, TripsEventTypes.Activated,
        TripsEventTypes.Completed, TripsEventTypes.Cancelled, TripsEventTypes.SearchRadiusChanged
    });
}
