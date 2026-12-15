using System.Text.Json;

using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Contracts.V2;
using WayCargo.Reviews.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Foundation.Tests;

public sealed class EventContractTests
{
    private static readonly Guid s_id = Guid.Parse("019afa1b-235e-7001-8000-000000000001");
    private static readonly DateTimeOffset s_at = new(2026, 12, 8, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public void EventFamiliesUseTheV1EnvelopeAndPublishOnlyPublicFields()
    {
        Check(CargoEventTypes.Published, "cargo.published.v1",
            new CargoChanged(s_id, s_id, CargoState.Published), "cargoId shipperId state orderId");
        Check(OrdersEventTypes.ApplicationSubmitted, "application.submitted.v1",
            new ApplicationChanged(s_id, s_id, s_id, s_id, s_id, ApplicationState.Pending, s_at),
            "applicationId cargoId tripId driverId shipperId state expiresAt orderId reasonCode");
        Check(PrimaryApplicationEventTypes.Submitted, "application.submitted.v2",
            new PrimaryApplicationChanged(s_id, s_id, s_id, s_id, ApplicationState.Pending, s_at),
            "applicationId cargoId driverId shipperId state expiresAt reasonCode");
        Check(OrdersEventTypes.ApplicationApproved, "application.approved.v1",
            new ApplicationApproved(s_id, s_id, s_id, s_id, s_id, ApplicationState.Approved, s_at, s_id),
            "applicationId cargoId tripId driverId shipperId state expiresAt orderId reasonCode");
        Check(OrdersEventTypes.OrderInTransit, "order.in-transit.v1",
            new OrderChanged(s_id, s_id, s_id, s_id, s_id, s_id, OrderState.InTransit),
            "orderId applicationId cargoId tripId driverId shipperId state reasonCode");
        Check(TripsEventTypes.PlanChanged, "trip.plan-changed.v1",
            new TripChanged(s_id, s_id, s_id, TripState.Planned, 12), "tripId vehicleId driverId state planVersion");
        Check(FleetEventTypes.Revised, "vehicle.revised.v1",
            new VehicleRevised(s_id, s_id), "vehicleId driverId");
        Check(DocumentsEventTypes.Reviewed, "document.reviewed.v1",
            new DocumentReviewed(s_id, s_id, s_id, DocumentPurpose.VehicleDocument, DocumentState.Approved),
            "documentId ownerId subjectId purpose state");
        Check(IdentityEventTypes.Suspended, "user.suspended.v1", new UserSuspended(s_id), "userId");
        Check(AdministrationEventTypes.DisputeOpened, "dispute.opened.v1",
            new DisputeChanged(s_id, s_id), "disputeId orderId");
        Check(ReviewsEventTypes.Moderated, "review.moderated.v1", new ReviewModerated(s_id, s_id),
            "reviewId orderId");
    }

    [Fact]
    public void ApprovedEventRequiresCreatedOrderAndApprovedState()
    {
        Assert.Throws<ArgumentException>(() =>
            new ApplicationApproved(s_id, s_id, s_id, s_id, s_id, ApplicationState.Pending, s_at, s_id));
        Assert.Throws<ArgumentException>(() =>
            new ApplicationApproved(s_id, s_id, s_id, s_id, s_id, ApplicationState.Approved, s_at, Guid.Empty));
        var payload = new ApplicationApproved(s_id, s_id, s_id, s_id, s_id, ApplicationState.Approved, s_at, s_id);
        string json = JsonSerializer.Serialize(payload, WireJson.Options);
        string missingOrder = json.Replace($""","orderId":"{s_id:D}" """.TrimEnd(), "", StringComparison.Ordinal);
        Assert.NotEqual(json, missingOrder);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ApplicationApproved>(missingOrder, WireJson.Options));
    }

    [Fact]
    public void MatchingCommandContainsOnlyTheJobId()
    {
        string json = JsonSerializer.Serialize(new ComputeMatching(s_id), WireJson.Options);
        Assert.Equal("matching.compute.v1", ComputeMatching.RoutingKey);
        Assert.Equal($$"""{"jobId":"{{s_id:D}}"}""", json);
    }

    private static void Check<T>(string type, string expectedType, T payload, string fields)
        where T : IIntegrationEventPayload
    {
        Guid eventId = Guid.CreateVersion7();
        Guid correlationId = Guid.CreateVersion7();
        Guid causationId = Guid.CreateVersion7();
        var envelope = new IntegrationEvent<T>(eventId, type, IntegrationEvent<T>.CurrentSchemaVersion,
            s_id, 9007199254740993, s_at, correlationId, causationId, payload);
        string initialDelivery = JsonSerializer.Serialize(envelope, WireJson.Options);
        using var document = JsonDocument.Parse(initialDelivery);
        JsonElement json = document.RootElement;
        Assert.Equal("waycargo.events.v1", IntegrationEvent<T>.Exchange);
        Assert.Equal(expectedType, json.GetProperty("type").GetString());
        Assert.Equal(1, json.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("9007199254740993", json.GetProperty("aggregateVersion").GetString());
        Assert.Equal("2026-12-08T10:30:00.0000000Z", json.GetProperty("occurredAt").GetString());
        Assert.Equal(fields.Split(' ').Order(StringComparer.Ordinal),
            json.GetProperty("payload").EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));

        string retry = initialDelivery.Replace("\"payload\":{", "\"payload\":{\"extra\":true,", StringComparison.Ordinal);
        Assert.Equal(envelope, JsonSerializer.Deserialize<IntegrationEvent<T>>(retry, WireJson.Options));
    }
}
