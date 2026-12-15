using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.Administration.Application;
using WayCargo.Administration.Infrastructure;
using WayCargo.Administration.Presentation;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Presentation;
using WayCargo.Notifications.Infrastructure;
using WayCargo.Orders.Application;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Presentation;
using WayCargo.Reviews.Application;
using WayCargo.Reviews.Contracts.V1;
using WayCargo.Reviews.Infrastructure;
using WayCargo.TestKit;

namespace WayCargo.Orders.Tests;

public sealed class A06PostgresTests(A06Database fixture) : IClassFixture<A06Database>
{
    [PostgresFact]
    public async Task InboxAndNotificationCommitTogetherAndHttpHidesOtherUsersNotifications()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        await using var host = await A06Host.StartAsync(scenario);
        var owner = scenario.Shipper;
        var stranger = scenario.First.Terms.DriverId;
        string token = await host.AddUserAsync(owner, BusinessRole.Shipper);
        string other = await host.AddUserAsync(stranger, BusinessRole.Driver);
        var ownerEvent = DocumentEvent(owner);
        var next = DocumentEvent(owner);

        async Task Deliver(OutboxMessage message, string? json = null)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<NotificationDelivery>().ProcessAsync(message.RoutingKey,
                message.MessageId, Encoding.UTF8.GetBytes(json ?? message.Body), default);
        }

        await Assert.ThrowsAsync<JsonException>(() => Deliver(ownerEvent, "{"));
        Assert.Equal(0L, await fixture.Database.ScalarAsync<long>(
            "SELECT count(*) FROM platform.inbox WHERE event_id=$1", ownerEvent.MessageId));
        await Task.WhenAll(Deliver(ownerEvent), Deliver(ownerEvent));
        await Deliver(next);
        Assert.Equal(1L, await fixture.Database.ScalarAsync<long>(
            "SELECT count(*) FROM notifications.notifications WHERE event_id=$1", ownerEvent.MessageId));

        using var first = await host.SendAsync(HttpMethod.Get, "/api/v1/notifications?limit=1", token);
        var page = await Read<NotificationPage>(first);
        Assert.Equal(2, page.UnreadCount);
        var item = Assert.Single(page.Items);
        Assert.Equal("Approved", item.Outcome);
        Assert.NotNull(page.NextCursor);
        using var second = await host.SendAsync(HttpMethod.Get, "/api/v1/notifications?limit=1&cursor=" + page.NextCursor, token);
        Assert.NotEqual(item.Id, Assert.Single((await Read<NotificationPage>(second)).Items).Id);
        using var privateList = await host.SendAsync(HttpMethod.Get, "/api/v1/notifications", other);
        Assert.Empty((await Read<NotificationPage>(privateList)).Items);
        string route = $"/api/v1/notifications/{item.Id}/read";
        using var forbidden = await host.SendAsync(HttpMethod.Post, route, other, key: "foreign", version: 1);
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
        using var noVersion = await host.SendAsync(HttpMethod.Post, route, token, key: "read");
        Assert.Equal((HttpStatusCode)428, noVersion.StatusCode);
        using var marked = await host.SendAsync(HttpMethod.Post, route, token, key: "read", version: 1);
        Assert.NotNull((await Read<Notification>(marked)).ReadAt);
        using var stale = await host.SendAsync(HttpMethod.Post, route, token, key: "read-new", version: 1);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var replay = await host.SendAsync(HttpMethod.Post, route, token, key: "read", version: 1);
        Assert.Equal(await marked.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task BothOrderParticipantsReviewOnceUnderConcurrencyAndModerationPreservesOwnReview()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        var delivered = await DeliverOrder(scenario);
        await using var host = await A06Host.StartAsync(scenario);
        string shipper = await host.AddUserAsync(delivered.ShipperId, BusinessRole.Shipper);
        string driver = await host.AddUserAsync(delivered.DriverId, BusinessRole.Driver, BusinessRole.Shipper);
        string outsider = await host.AddUserAsync(Guid.CreateVersion7(), BusinessRole.Shipper);
        var admin = await host.AddAdminAsync();
        string path = $"/api/v1/orders/{delivered.Id}/review";
        var body = new { rating = 5, comment = (string?)null };
        using var early = await host.SendAsync(HttpMethod.Post, path, shipper, body, "early");
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        using var earlyDriver = await host.SendAsync(HttpMethod.Post, path, driver, body, "early");
        Assert.Equal(HttpStatusCode.Conflict, earlyDriver.StatusCode);
        await PostgresOrderLifecycleTests.Move(scenario, delivered, delivered.ShipperId, OrderState.Closed);
        using var deniedOutsider = await host.SendAsync(HttpMethod.Post, path, outsider, body, "outsider");
        Assert.Equal(HttpStatusCode.NotFound, deniedOutsider.StatusCode);

        using var none = await host.SendAsync(HttpMethod.Get, path, shipper);
        Assert.Equal(HttpStatusCode.NoContent, none.StatusCode);

        using var invalid = await host.SendAsync(HttpMethod.Post, path, shipper, new { rating = 6 }, "invalid");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        var tampered = new { rating = 3, comment = "Synthetic", authorId = delivered.ShipperId,
            recipientId = delivered.DriverId, recipientRole = "Driver" };
        var attempts = await Task.WhenAll(host.SendAsync(HttpMethod.Post, path, shipper, body, "first"),
            host.SendAsync(HttpMethod.Post, path, shipper, body, "second"),
            host.SendAsync(HttpMethod.Post, path, driver, tampered, "first"),
            host.SendAsync(HttpMethod.Post, path, driver, tampered, "second"));
        using var first = attempts[0];
        using var second = attempts[1];
        using var driverFirst = attempts[2];
        using var driverSecond = attempts[3];
        var winner = Assert.Single(attempts[..2], attempt => attempt.StatusCode == HttpStatusCode.Created);
        Assert.Single(attempts[..2], attempt => attempt.StatusCode == HttpStatusCode.Conflict);
        var driverWinner = Assert.Single(attempts[2..], attempt => attempt.StatusCode == HttpStatusCode.Created);
        Assert.Single(attempts[2..], attempt => attempt.StatusCode == HttpStatusCode.Conflict);
        var review = await Read<ReviewReceipt>(winner);
        var reverse = await Read<ReviewReceipt>(driverWinner);
        Assert.Equal((delivered.DriverId, ReviewRecipientRole.Driver), (review.RecipientId, review.RecipientRole));
        Assert.Equal((delivered.ShipperId, ReviewRecipientRole.Shipper), (reverse.RecipientId, reverse.RecipientRole));
        using var replay = await host.SendAsync(HttpMethod.Post, path, shipper, body, winner == first ? "first" : "second");
        Assert.Equal(review, await Read<ReviewReceipt>(replay));
        Assert.Equal(2L, await fixture.Database.ScalarAsync<long>("SELECT count(*) FROM reviews.reviews WHERE order_id=$1", delivered.Id));

        using var own = await host.SendAsync(HttpMethod.Get, path, shipper);
        var written = await Read<OwnReview>(own);
        Assert.Equal((5, false), (written.Rating, written.Hidden));
        using var reverseOwn = await host.SendAsync(HttpMethod.Get, path, driver);
        Assert.Equal(3, (await Read<OwnReview>(reverseOwn)).Rating);
        using var denied = await host.SendAsync(HttpMethod.Get, path, outsider);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        string publicPath = $"/api/v1/drivers/{delivered.DriverId}/reviews";
        using var listed = await host.SendAsync(HttpMethod.Get, publicPath);
        var ratings = await Read<ReviewPage>(listed);
        Assert.Equal(1, ratings.Count);
        Assert.Equal(5m, ratings.Average);
        Assert.DoesNotContain(delivered.ShipperId.ToString(), await listed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        string moderate = $"/api/v1/admin/reviews/{review.Id}/moderate";
        var moderation = new { hidden = true, reason = "Synthetic policy decision" };
        using var forbidden = await host.SendAsync(HttpMethod.Post, moderate, shipper, moderation, "mod", 1);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var hidden = await host.SendAsync(HttpMethod.Post, moderate, admin.Token, moderation, "mod", 1);
        Assert.Equal(HttpStatusCode.OK, hidden.StatusCode);
        using var after = await host.SendAsync(HttpMethod.Get, publicPath);
        Assert.Null((await Read<ReviewPage>(after)).Average);
        using var ownHidden = await host.SendAsync(HttpMethod.Get, path, shipper);
        Assert.True((await Read<OwnReview>(ownHidden)).Hidden);
        using var adminList = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/reviews", admin.Token);
        var entries = (await Read<AdminReviewPage>(adminList)).Items;
        var moderated = Assert.Single(entries, item => item.Id == review.Id);
        Assert.Equal((review.Id, delivered.Id, true, 2L), (moderated.Id, moderated.OrderId, moderated.Hidden, moderated.Version));
        Assert.False(string.IsNullOrEmpty(moderated.DriverName));
        var reverseEntry = Assert.Single(entries, item => item.Id == reverse.Id);
        Assert.Equal((delivered.DriverId, delivered.ShipperId, ReviewRecipientRole.Shipper),
            (reverseEntry.AuthorId, reverseEntry.RecipientId, reverseEntry.RecipientRole));
        Assert.NotNull(reverseEntry.AuthorName);
        Assert.NotNull(reverseEntry.RecipientName);
        using var suspended = await host.SendAsync(HttpMethod.Post, $"/api/v1/admin/users/{delivered.DriverId}/suspend",
            admin.Token, new { reason = "Synthetic suspension" }, "suspend", 1);
        Assert.Equal(HttpStatusCode.OK, suspended.StatusCode);
        using var blocked = await host.SendAsync(HttpMethod.Post, path, driver, body, "blocked");
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        using var deniedList = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/reviews", shipper);
        Assert.Equal(HttpStatusCode.Forbidden, deniedList.StatusCode);
        Assert.Equal(1L, await fixture.Database.ScalarAsync<long>("""
            SELECT count(*) FROM administration.audit a JOIN platform.outbox o USING(correlation_id)
            WHERE a.resource_id=$1 AND a.actor_id=$2 AND a.reason=$3 AND o.routing_key='review.moderated.v1'
            """, review.Id, admin.Id, moderation.reason));

        using var spec = await host.SendAsync(HttpMethod.Get, "/openapi/v1.json");
        var openApi = await spec.Content.ReadAsStringAsync();
        Assert.Contains("/api/v1/orders/{id}/review", openApi);
        Assert.Contains("Idempotency-Key", openApi);
        Assert.Contains("bearer", openApi);
    }

    [PostgresFact]
    public async Task CancelledOrderCannotBeReviewed()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        var (order, _, _) = await PostgresOrderLifecycleTests.Prepare(scenario);
        await PostgresOrderLifecycleTests.Move(scenario, order, order.ShipperId, OrderState.Cancelled,
            reason: "Synthetic cancellation");
        await using var host = await A06Host.StartAsync(scenario);
        string driver = await host.AddUserAsync(order.DriverId, BusinessRole.Driver);
        using var denied = await host.SendAsync(HttpMethod.Post, $"/api/v1/orders/{order.Id}/review", driver,
            new { rating = 4 }, "cancelled");
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
    }

    [Fact]
    public void SameAccountOnBothSidesCannotReviewItself()
    {
        Guid user = Guid.NewGuid();
        var actor = new ActorSnapshot(user, 1, true, true, [BusinessRole.Driver, BusinessRole.Shipper]);
        var order = new OrderAccessSnapshot(Guid.NewGuid(), 5, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            user, user, OrderState.Closed, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1));
        Assert.Equal(ErrorCodes.StateConflict, Assert.Throws<ContractFailure>(() => ReviewRules.Resolve(order, actor)).Code);
    }

    [PostgresFact]
    public async Task DisputeChecksEvidenceAndRollsBackBeforeConcurrentOpenAndAuditedResolution()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        var order = await DeliverOrder(scenario);
        await using var host = await A06Host.StartAsync(scenario);
        string shipper = await host.AddUserAsync(order.ShipperId, BusinessRole.Shipper);
        string driver = await host.AddUserAsync(order.DriverId, BusinessRole.Driver);
        string outsider = await host.AddUserAsync(Guid.CreateVersion7(), BusinessRole.Shipper);
        var admin = await host.AddAdminAsync();
        string path = $"/api/v1/orders/{order.Id}/disputes";
        var good = await Evidence(order.Id, order.ShipperId);
        var crossOrder = await Evidence(Guid.NewGuid(), order.ShipperId);
        var crossOwner = await Evidence(order.Id, order.DriverId);
        foreach (var invalid in new[] { crossOrder, crossOwner })
        {
            using var invalidProof = await host.SendAsync(HttpMethod.Post, path, shipper,
                new { reason = "Incident", evidenceIds = new[] { invalid } }, invalid.ToString(), order.Version);
            Assert.Equal(HttpStatusCode.NotFound, invalidProof.StatusCode);
        }

        var body = new { reason = "Delivery incident", evidenceIds = new[] { good } };
        using var denied = await host.SendAsync(HttpMethod.Post, path, outsider, body, "outside", order.Version);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var stale = await host.SendAsync(HttpMethod.Post, path, shipper, body, "stale", order.Version - 1);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        await fixture.Database.ScalarAsync<object>("""
            ALTER TABLE platform.outbox ADD CONSTRAINT a06_test_rollback CHECK (routing_key <> 'dispute.opened.v1') NOT VALID
            """);
        try
        {
            using var failed = await host.SendAsync(HttpMethod.Post, path, shipper, body, "first", order.Version);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Equal(order.Version, await fixture.Database.ScalarAsync<long>("SELECT version FROM orders.orders WHERE id=$1", order.Id));
            Assert.False(await fixture.Database.ScalarAsync<bool>("SELECT has_open_dispute FROM orders.orders WHERE id=$1", order.Id));
            Assert.Equal(0L, await fixture.Database.ScalarAsync<long>("SELECT count(*) FROM administration.disputes WHERE order_id=$1", order.Id));
        }
        finally
        {
            await fixture.Database.ScalarAsync<object>("ALTER TABLE platform.outbox DROP CONSTRAINT a06_test_rollback");
        }

        var opened = await Task.WhenAll(host.SendAsync(HttpMethod.Post, path, shipper, body, "first", order.Version),
            host.SendAsync(HttpMethod.Post, path, driver, new { reason = "Same incident" }, "second", order.Version));
        using var first = opened[0];
        using var second = opened[1];
        var created = Assert.Single(opened, item => item.StatusCode == HttpStatusCode.Created);
        Assert.Single(opened, item => item.StatusCode == HttpStatusCode.PreconditionFailed);
        var dispute = await Read<Dispute>(created);
        Assert.True(await fixture.Database.ScalarAsync<bool>("SELECT has_open_dispute FROM orders.orders WHERE id=$1", order.Id));
        using var show = await host.SendAsync(HttpMethod.Get, created.Headers.Location!.ToString(), driver);
        Assert.Equal(HttpStatusCode.OK, show.StatusCode);
        using var hidden = await host.SendAsync(HttpMethod.Get, created.Headers.Location!.ToString(), outsider);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

        using var ofOrder = await host.SendAsync(HttpMethod.Get, path, driver);
        Assert.Equal(dispute.Id, Assert.Single(await Read<Dispute[]>(ofOrder)).Id);
        using var foreignList = await host.SendAsync(HttpMethod.Get, path, outsider);
        Assert.Equal(HttpStatusCode.NotFound, foreignList.StatusCode);
        using var adminDisputes = await host.SendAsync(HttpMethod.Get, path, admin.Token);
        Assert.Equal(dispute.Id, Assert.Single(await Read<Dispute[]>(adminDisputes)).Id);
        string adminOrder = $"/api/v1/admin/orders/{order.Id}";
        using var orderDenied = await host.SendAsync(HttpMethod.Get, adminOrder, shipper);
        Assert.Equal(HttpStatusCode.Forbidden, orderDenied.StatusCode);
        using var orderRead = await host.SendAsync(HttpMethod.Get, adminOrder, admin.Token);
        var orderDetails = await Read<AdminOrderView>(orderRead);
        Assert.True(orderDetails.Order.HasOpenDispute);
        Assert.NotNull(orderDetails.Shipper);
        Assert.NotNull(orderDetails.Driver);
        using var orderMissing = await host.SendAsync(HttpMethod.Get, $"/api/v1/admin/orders/{Guid.NewGuid()}", admin.Token);
        Assert.Equal(HttpStatusCode.NotFound, orderMissing.StatusCode);
        using var newest = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/orders?limit=100", admin.Token);
        var ids = (await Read<OrderPage<OrderView>>(newest)).Items.Select(item => item.Order.Id.ToString()).ToArray();
        Assert.Equal(ids.OrderDescending(StringComparer.Ordinal), ids);
        string caseOf = $"/api/v1/admin/disputes/{dispute.Id}";
        using var caseDenied = await host.SendAsync(HttpMethod.Get, caseOf, shipper);
        Assert.Equal(HttpStatusCode.Forbidden, caseDenied.StatusCode);
        using var caseRead = await host.SendAsync(HttpMethod.Get, caseOf, admin.Token);
        var details = await Read<DisputeCase>(caseRead);
        Assert.Equal(dispute.Id, details.Dispute.Id);
        Assert.NotNull(details.Shipper);
        Assert.NotNull(details.Driver);
        Assert.Contains(dispute.Id, await OpenDisputesAsync());

        string resolve = $"/api/v1/admin/disputes/{dispute.Id}/resolve";
        var resolution = new { resolution = "Evidence reviewed" };
        using var notAdmin = await host.SendAsync(HttpMethod.Post, resolve, driver, resolution, "resolve", 1);
        Assert.Equal(HttpStatusCode.Forbidden, notAdmin.StatusCode);
        using var resolved = await host.SendAsync(HttpMethod.Post, resolve, admin.Token, resolution, "resolve", 1);
        var outcome = await Read<Dispute>(resolved);
        Assert.False(outcome.IsOpen);
        Assert.Equal(admin.Id, outcome.ResolvedBy);
        Assert.DoesNotContain(dispute.Id, await OpenDisputesAsync());
        using var replay = await host.SendAsync(HttpMethod.Post, resolve, admin.Token, resolution, "resolve", 1);
        Assert.Equal(outcome.Id, (await Read<Dispute>(replay)).Id);
        Assert.False(await fixture.Database.ScalarAsync<bool>("SELECT has_open_dispute FROM orders.orders WHERE id=$1", order.Id));
        Assert.Equal(1L, await fixture.Database.ScalarAsync<long>("""
            SELECT count(*) FROM administration.audit a JOIN platform.outbox o USING(correlation_id)
            WHERE a.resource_id=$1 AND a.actor_id=$2 AND a.reason=$3 AND o.routing_key='dispute.resolved.v1'
            """, dispute.Id, admin.Id, resolution.resolution));
        await Assert.ThrowsAsync<PostgresException>(() => fixture.Database.ScalarAsync<object>(
            "DELETE FROM administration.audit WHERE resource_id=$1", dispute.Id));

        async Task<Guid[]> OpenDisputesAsync()
        {
            using var queue = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/disputes?open=true&limit=100", admin.Token);
            return [.. (await Read<AdministrativePage<Dispute>>(queue)).Items.Select(item => item.Id)];
        }
    }

    [PostgresFact]
    public async Task DisputeAndAutomaticClosureCannotBothWin()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        var order = await DeliverOrder(scenario);
        await using var host = await A06Host.StartAsync(scenario);
        string shipper = await host.AddUserAsync(order.ShipperId, BusinessRole.Shipper);
        await fixture.Database.ScalarAsync<object>("""
            UPDATE orders.orders SET auto_close_at=statement_timestamp(),
                snapshot=jsonb_set(snapshot,'{deliveredAt}',to_jsonb(to_char((now() - interval '73 hours') AT TIME ZONE 'UTC',
                    'YYYY-MM-DD"T"HH24:MI:SS"Z"')))
            WHERE id=$1
            """, order.Id);
        var open = host.SendAsync(HttpMethod.Post, $"/api/v1/orders/{order.Id}/disputes", shipper,
            new { reason = "Disputed delivery" }, "open", order.Version);
        var sweep = PostgresOrderLifecycleTests.Sweep(scenario);
        await Task.WhenAll(open, sweep);
        using var response = await open;
        var current = await scenario.As(order.ShipperId, sp => sp.GetRequiredService<IOrderReadService>()
            .GetAsync(order.Id, ReadMode.Snapshot, default));
        if (response.StatusCode == HttpStatusCode.Created)
        {
            Assert.Equal(0, await sweep);
            Assert.Equal(OrderState.Delivered, current!.State);
        }
        else
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
            Assert.Equal(1, await sweep);
            Assert.Equal(OrderState.Closed, current!.State);
        }
        var count = await fixture.Database.ScalarAsync<long>(
            "SELECT count(*) FROM administration.disputes WHERE order_id=$1", order.Id);
        Assert.Equal(response.StatusCode == HttpStatusCode.Created ? 1L : 0L, count);
    }

    [PostgresFact]
    public async Task AdministrativeSuspensionReusesIdentityAndWritesOneCorrelatedAudit()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        await using var host = await A06Host.StartAsync(scenario);
        var admin = await host.AddAdminAsync();
        var shipper = scenario.Shipper;
        string user = await host.AddUserAsync(shipper, BusinessRole.Shipper);
        using var blockedList = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/users", user);
        Assert.Equal(HttpStatusCode.Forbidden, blockedList.StatusCode);
        using var blockedOrders = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/orders", user);
        Assert.Equal(HttpStatusCode.Forbidden, blockedOrders.StatusCode);
        using var orders = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/orders", admin.Token);
        Assert.Equal(HttpStatusCode.OK, orders.StatusCode);
        using var list = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/users?limit=1", admin.Token);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("nextCursor", await list.Content.ReadAsStringAsync());
        string path = $"/api/v1/admin/users/{shipper}/suspend";
        var body = new { reason = "Synthetic account rule violation" };
        using var wrong = await host.SendAsync(HttpMethod.Post, path, admin.Token, body, "suspend", 2);
        Assert.Equal(HttpStatusCode.PreconditionFailed, wrong.StatusCode);
        using var suspended = await host.SendAsync(HttpMethod.Post, path, admin.Token, body, "suspend", 1);
        Assert.False((await Read<ActorSnapshot>(suspended)).Enabled);
        using var replay = await host.SendAsync(HttpMethod.Post, path, admin.Token, body, "suspend", 1);
        Assert.Equal(await suspended.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        using var staleSession = await host.SendAsync(HttpMethod.Get, "/api/v1/notifications", user);
        Assert.Equal(HttpStatusCode.Forbidden, staleSession.StatusCode);
        using var refreshed = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/users?limit=100", admin.Token);
        var blocked = Assert.Single((await Read<AdminUsersPage>(refreshed)).Items, item => item.Account.Id == shipper);
        Assert.Equal(body.reason, blocked.SuspensionReason);
        Assert.NotNull(blocked.SuspendedAt);
        Assert.False(string.IsNullOrEmpty(blocked.DisplayName));
        using var auditRead = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/audit?limit=1", admin.Token);
        var entry = Assert.Single((await Read<AdministrativePage<AdministrativeAudit>>(auditRead)).Items);
        Assert.Equal(("user.suspended", shipper, blocked.DisplayName), (entry.Operation, entry.ResourceId, entry.UserName));
        Assert.False(string.IsNullOrEmpty(entry.ActorName));
        Assert.Equal(1L, await fixture.Database.ScalarAsync<long>("""
            SELECT count(*) FROM administration.audit a JOIN platform.outbox o USING(correlation_id)
            WHERE a.resource_id=$1 AND a.actor_id=$2 AND a.reason=$3 AND o.routing_key='user.suspended.v1'
            """, shipper, admin.Id, body.reason));
    }

    internal static OutboxMessage DocumentEvent(Guid owner)
    {
        var id = Guid.CreateVersion7();
        return OutboxMessage.FromEvent(new IntegrationEvent<DocumentReviewed>(Guid.CreateVersion7(),
            DocumentsEventTypes.Reviewed, 1, id, 2, DateTimeOffset.UtcNow, Guid.CreateVersion7(), Guid.CreateVersion7(),
            new(id, owner, owner, DocumentPurpose.DriverLicense, DocumentState.Approved)));
    }

    private async Task<Guid> Evidence(Guid order, Guid owner)
    {
        var id = Guid.CreateVersion7();
        await fixture.Database.ScalarAsync<object>("""
            INSERT INTO documents.documents(id,version,owner_id,subject_id,purpose,state,object_key,format,size_bytes,sha256,created_at)
            VALUES ($1,1,$2,$3,'DisputeEvidence','Available',$4,'Pdf',100,repeat('a',64),clock_timestamp())
            """, id, owner, order, "synthetic/" + id);
        return id;
    }

    private static async Task<OrderAccessSnapshot> DeliverOrder(Scenario scenario)
    {
        var (order, pickup, delivery) = await PostgresOrderLifecycleTests.Prepare(scenario);
        var loaded = await PostgresOrderLifecycleTests.Move(scenario, order, order.DriverId, OrderState.Loaded, pickup);
        var transit = await PostgresOrderLifecycleTests.Move(scenario, loaded, order.DriverId, OrderState.InTransit);
        var evidence = Guid.CreateVersion7();
        await scenario.Seed(evidence, new DocumentSnapshot(evidence, 1, order.DriverId, order.Id,
            DocumentPurpose.DeliveryEvidence, DocumentState.Available));
        return await PostgresOrderLifecycleTests.Move(scenario, transit, order.DriverId, OrderState.Delivered, delivery, evidence);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        string json = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {json}");
        return JsonSerializer.Deserialize<T>(json, WireJson.Options)!;
    }
}
