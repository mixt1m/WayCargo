using System.Text.Json;

using Microsoft.Extensions.Logging.Abstractions;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Hosting.Messaging;

namespace WayCargo.Platform.Tests;

public sealed class PlatformUnitTests
{
    [Theory]
    [InlineData("cargo.published.v1", true)]
    [InlineData("order.in-transit.v1", true)]
    [InlineData("matching.compute.v1", true)]
    [InlineData("Cargo.Published.v1", false)]
    [InlineData("cargo.published", false)]
    [InlineData("cargo.*.v1", false)]
    [InlineData("cargo..v1", false)]
    [InlineData("", false)]
    public void RoutingKeysAreLowercaseAndVersioned(string value, bool expected) =>
        Assert.Equal(expected, PostgresOutbox.IsRoutingKey(value));

    [Fact]
    public void EventEnvelopeUsesWireFormatAndCarriesNoTransportDetails()
    {
        var id = Guid.Parse("01938a6e-0000-7000-8000-000000000001");
        var message = new IntegrationEvent<SampleChanged>(id, "sample.changed.v1", 1, id, 3,
            new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero), id, id, new(id, 9_007_199_254_740_993));

        var outbox = OutboxMessage.FromEvent(message);
        using var json = JsonDocument.Parse(outbox.Body);
        var root = json.RootElement;

        Assert.Equal(id, outbox.MessageId);
        Assert.Equal("sample.changed.v1", outbox.RoutingKey);
        Assert.Equal(3, outbox.AggregateVersion);
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("3", root.GetProperty("aggregateVersion").GetString());
        Assert.Equal("2026-12-09T10:00:00.0000000Z", root.GetProperty("occurredAt").GetString());
        Assert.Equal("9007199254740993", root.GetProperty("payload").GetProperty("amount").GetString());
    }

    [Fact]
    public void RetryDelayGrowsExponentiallyUpToTheLimit()
    {
        var dispatcher = new OutboxDispatcher(null!, null!, new OutboxOptions
        {
            RetryBaseDelay = TimeSpan.FromSeconds(2),
            RetryMaxDelay = TimeSpan.FromSeconds(30)
        }, TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);

        Assert.Equal(TimeSpan.FromSeconds(2), dispatcher.RetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(8), dispatcher.RetryDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(30), dispatcher.RetryDelay(10));
        Assert.Equal(TimeSpan.FromSeconds(30), dispatcher.RetryDelay(int.MaxValue));
    }

    [Fact]
    public void IdempotencyKeysAreBounded()
    {
        var actor = Guid.CreateVersion7();
        new IdempotencyKey(actor, "cargo.create", new string('k', 128), "hash").Validate();
        Assert.Throws<ArgumentException>(() =>
            new IdempotencyKey(actor, "cargo.create", new string('k', 129), "hash").Validate());
        Assert.Throws<ArgumentException>(() => new IdempotencyKey(Guid.Empty, "cargo.create", "k", "hash").Validate());
        Assert.Throws<ArgumentException>(() => new IdempotencyKey(actor, "", "k", "hash").Validate());
    }

    [Fact]
    public void OptionsRejectUnsafeValues()
    {
        new OutboxOptions().Validate();
        new RabbitMqOptions().Validate();
        Assert.Throws<InvalidOperationException>(() => new OutboxOptions { BatchSize = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new OutboxOptions { RetryMaxDelay = TimeSpan.Zero }.Validate());
        Assert.Throws<InvalidOperationException>(() => new RabbitMqOptions { Uri = "http://localhost" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new RabbitMqOptions { MaxDeliveries = 0 }.Validate());
    }

    [Fact]
    public void SubscriptionQueuesAreDerivedFromTheConsumerName()
    {
        var subscription = new ConsumerSubscription("notifications", ["order.*.v1"], 1, (_, _) => Task.CompletedTask);
        Assert.Equal("waycargo.notifications", subscription.Queue);
        Assert.Equal("waycargo.notifications.retry", subscription.RetryQueue);
        Assert.Equal("waycargo.notifications.dlq", subscription.DeadLetterQueue);
    }
}
