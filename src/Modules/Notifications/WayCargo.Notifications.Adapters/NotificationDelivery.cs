using System.Text.Json;

using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Contracts.V2;
using WayCargo.Reviews.Contracts.V1;

namespace WayCargo.Notifications.Infrastructure;

public sealed class NotificationDelivery(PostgresUnitOfWork unitOfWork, PostgresInbox inbox,
    NotificationStore store, IOrderReadService orders)
{
    public const string Consumer = "notifications-v1";

    public static IReadOnlyList<string> Bindings { get; } = Array.AsReadOnly(new[]
    {
        CargoEventTypes.Published, CargoEventTypes.Revised, CargoEventTypes.Assigned, CargoEventTypes.Republished,
        CargoEventTypes.Completed, CargoEventTypes.Cancelled, CargoEventTypes.Expired,
        OrdersEventTypes.ApplicationSubmitted, OrdersEventTypes.ApplicationApproved, OrdersEventTypes.ApplicationRejected,
        OrdersEventTypes.ApplicationWithdrawn, OrdersEventTypes.ApplicationExpired, OrdersEventTypes.ApplicationInvalidated,
        PrimaryApplicationEventTypes.Submitted, PrimaryApplicationEventTypes.Rejected, PrimaryApplicationEventTypes.Withdrawn,
        PrimaryApplicationEventTypes.Expired, PrimaryApplicationEventTypes.Invalidated,
        OrdersEventTypes.OrderConfirmed, OrdersEventTypes.OrderLoaded, OrdersEventTypes.OrderInTransit,
        OrdersEventTypes.OrderDelivered, OrdersEventTypes.OrderClosed, OrdersEventTypes.OrderCancelled,
        DocumentsEventTypes.Reviewed, AdministrationEventTypes.DisputeOpened, AdministrationEventTypes.DisputeResolved,
        ReviewsEventTypes.Moderated
    });

    public Task ProcessAsync(string type, Guid eventId, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (!Bindings.Contains(type) || eventId == Guid.Empty || body.Length is 0 or > 65_536)
            throw new InvalidDataException("Invalid notification delivery.");

        return unitOfWork.ExecuteAsync(async token =>
        {
            if (!await inbox.TryRecordAsync(Consumer, eventId, token)) return false;

            var delivery = type.Split('.')[0] switch
            {
                "cargo" => Parse<CargoChanged>(payload => [payload.ShipperId]),
                "application" when type == OrdersEventTypes.ApplicationApproved =>
                    Parse<ApplicationApproved>(payload => [payload.ShipperId, payload.DriverId]),
                "application" when type.EndsWith(".v2", StringComparison.Ordinal) =>
                    Parse<PrimaryApplicationChanged>(payload => [payload.ShipperId, payload.DriverId]),
                "application" => Parse<ApplicationChanged>(payload => [payload.ShipperId, payload.DriverId]),
                "order" => Parse<OrderChanged>(payload => [payload.ShipperId, payload.DriverId]),
                "document" => Parse<DocumentReviewed>(payload => [payload.OwnerId], outcome: payload => payload.State switch
                {
                    DocumentState.Approved => nameof(DocumentState.Approved),
                    DocumentState.Rejected => nameof(DocumentState.Rejected),
                    _ => throw new InvalidDataException("A reviewed document needs a decision.")
                }),
                "dispute" => Parse<DisputeChanged>(_ => [], payload => payload.OrderId),
                "review" => Parse<ReviewModerated>(_ => [], payload => payload.OrderId),
                _ => throw new InvalidDataException("Unsupported notification event.")
            };

            var recipients = delivery.Recipients;
            if (delivery.OrderId is { } id)
            {
                var order = await orders.GetAsync(id, ReadMode.Snapshot, token)
                    ?? throw new InvalidDataException("The notification order does not exist.");
                recipients = [order.ShipperId, order.DriverId];
            }

            foreach (var recipient in recipients.Distinct())
            {
                if (recipient == Guid.Empty) throw new InvalidDataException("Missing notification recipient.");
                await store.AddAsync(eventId, recipient, delivery.ResourceId, type, delivery.At, delivery.Outcome, token);
            }
            return true;
        }, ct);

        Delivery Parse<T>(Func<T, Guid[]> recipients, Func<T, Guid>? orderId = null, Func<T, string>? outcome = null)
            where T : IIntegrationEventPayload
        {
            var envelope = JsonSerializer.Deserialize<IntegrationEvent<T>>(body.Span, WireJson.Options);
            if (envelope is null || envelope.Type != type || envelope.EventId != eventId ||
                envelope.SchemaVersion != IntegrationEvent<T>.CurrentSchemaVersion ||
                envelope.AggregateId == Guid.Empty || envelope.AggregateVersion < 1 ||
                envelope.OccurredAt == default || envelope.Payload is null)
                throw new InvalidDataException("Invalid notification event envelope.");
            return new(envelope.AggregateId, envelope.OccurredAt, recipients(envelope.Payload),
                orderId?.Invoke(envelope.Payload), outcome?.Invoke(envelope.Payload));
        }
    }

    private sealed record Delivery(Guid ResourceId, DateTimeOffset At, Guid[] Recipients, Guid? OrderId, string? Outcome);
}
