using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;

using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Hosting.Messaging;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Hosting.Projections;

public sealed class ProjectionDelivery(MongoReadModels models, ICargoCardProjectionSource cargo,
    IOrderHistoryProjectionSource history, TimeProvider timeProvider)
{
    public const string Consumer = "mongo-projections-v1";
    public const string MeterName = "WayCargo.Projections";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Deliveries = Meter.CreateCounter<long>("waycargo.projection.deliveries");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("waycargo.projection.duration", "s");
    private static readonly Histogram<double> Lag = Meter.CreateHistogram<double>("waycargo.projection.lag", "s");

    public static IReadOnlyList<string> Bindings { get; } = Array.AsReadOnly(new[]
    {
        CargoEventTypes.Published, CargoEventTypes.Revised, CargoEventTypes.Assigned, CargoEventTypes.Republished,
        CargoEventTypes.Completed, CargoEventTypes.Cancelled, CargoEventTypes.Expired,
        OrdersEventTypes.OrderConfirmed, OrdersEventTypes.OrderLoaded, OrdersEventTypes.OrderInTransit,
        OrdersEventTypes.OrderDelivered, OrdersEventTypes.OrderClosed, OrdersEventTypes.OrderCancelled,
        AdministrationEventTypes.DisputeOpened, AdministrationEventTypes.DisputeResolved
    });

    public async Task ProcessAsync(ReceivedMessage message, CancellationToken ct)
    {
        var started = timeProvider.GetTimestamp();
        string projection = "unknown";
        string outcome = "error";
        try
        {
            if (!Bindings.Contains(message.RoutingKey) || message.Body.Length is 0 or > 65_536 ||
                !Guid.TryParseExact(message.MessageId, "D", out var eventId) || eventId == Guid.Empty)
                throw new InvalidDataException("Invalid projection delivery.");

            DateTimeOffset occurredAt;
            if (message.RoutingKey.StartsWith("cargo.", StringComparison.Ordinal))
            {
                projection = "cargo_cards";
                var envelope = Parse<CargoChanged>(message, eventId, x => x.CargoId);
                var revision = await cargo.FindAsync(envelope.AggregateId, ct);
                if (revision is null && envelope.Payload.State is CargoState.Assigned or CargoState.Completed or CargoState.Cancelled or CargoState.Expired)
                    revision = new(envelope.AggregateId, envelope.AggregateVersion, null);
                if (revision is null || revision.Version < envelope.AggregateVersion)
                    throw new InvalidDataException("Cargo revision is not available.");
                await models.ApplyCardAsync(revision, ct);
                occurredAt = envelope.OccurredAt;
            }
            else
            {
                projection = "order_history";
                if (message.RoutingKey.StartsWith("order.", StringComparison.Ordinal))
                {
                    var envelope = Parse<OrderChanged>(message, eventId, x => x.OrderId);
                    await CatchUpHistoryAsync(envelope.AggregateId, envelope.AggregateVersion, ct);
                    occurredAt = envelope.OccurredAt;
                }
                else
                {
                    var envelope = Parse<DisputeChanged>(message, eventId, x => x.DisputeId);
                    var version = await history.GetCurrentVersionAsync(envelope.Payload.OrderId, ct)
                        ?? throw new InvalidDataException("Disputed order is not available.");
                    await CatchUpHistoryAsync(envelope.Payload.OrderId, version, ct);
                    occurredAt = envelope.OccurredAt;
                }
            }
            outcome = "success";
            Lag.Record(Math.Max(0, (timeProvider.GetUtcNow() - occurredAt).TotalSeconds),
                new KeyValuePair<string, object?>("projection", projection));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            var tags = new TagList { { "projection", projection }, { "outcome", outcome } };
            Deliveries.Add(1, tags);
            Duration.Record(timeProvider.GetElapsedTime(started).TotalSeconds, tags);
        }
    }

    private async Task CatchUpHistoryAsync(Guid orderId, long through, CancellationToken ct)
    {
        // Delivery and rebuild write each order's history in version order, awaiting each write.
        // Therefore a higher persisted version implies the preceding rows were already written.
        long after = await models.LatestHistoryVersionAsync(orderId, ct);
        while (after < through)
        {
            var page = await history.ReadAsync(orderId, after, through, MongoReadModels.BatchSize, ct);
            if (page.Count == 0) throw new InvalidDataException("Order history revision is not available.");
            foreach (var row in page) await models.ApplyHistoryAsync(row, ct);
            after = page[^1].Version;
        }
    }

    private static IntegrationEvent<T> Parse<T>(ReceivedMessage message, Guid eventId, Func<T, Guid> aggregate)
        where T : IIntegrationEventPayload
    {
        var envelope = JsonSerializer.Deserialize<IntegrationEvent<T>>(message.Body, WireJson.Options);
        if (envelope is null || envelope.Type != message.RoutingKey || envelope.EventId != eventId ||
            envelope.SchemaVersion != IntegrationEvent<T>.CurrentSchemaVersion ||
            envelope.AggregateId == Guid.Empty || envelope.AggregateVersion < 1 ||
            envelope.OccurredAt == default || envelope.Payload is null || envelope.AggregateId != aggregate(envelope.Payload))
            throw new InvalidDataException("Invalid projection event envelope.");
        return envelope;
    }
}
