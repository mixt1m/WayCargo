using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Hosting.Messaging;
using WayCargo.Notifications.Infrastructure;
using WayCargo.TestKit;

namespace WayCargo.Orders.Tests;

public sealed class A06BrokerFactAttribute : FactAttribute
{
    public const string RabbitVariable = "WAYCARGO_TEST_RABBITMQ";

    public A06BrokerFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(RabbitVariable)) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable)))
            Skip = "Configure both the disposable PostgreSQL and RabbitMQ test instances.";
    }
}

public sealed class A06BrokerTests(A06Database fixture) : IClassFixture<A06Database>
{
    [A06BrokerFact]
    public async Task OutboxWaitsForEveryQueueAndRetriesWithTheSameEventId()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        await using var host = await A06Host.StartAsync(scenario);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var key = CargoEventTypes.Published;
        var production = BrokerTopology.Platform(NotificationDelivery.Consumer, NotificationDelivery.Bindings);
        Assert.Equal(3, production.RequiredRecipients(key).Count());

        string first = "fanout-a-" + Guid.NewGuid().ToString("N");
        string second = "fanout-b-" + Guid.NewGuid().ToString("N");
        string firstQueue = "waycargo." + first;
        string secondQueue = "waycargo." + second;
        var topology = new BrokerTopology((first, [key]), (second, [key]));
        var options = new RabbitMqOptions { Uri = Environment.GetEnvironmentVariable(A06BrokerFactAttribute.RabbitVariable)! };
        await using var broker = new RabbitMqConnection(options);
        var connection = await broker.GetAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await broker.DeclareExchangeAsync(channel, ct);
        await channel.QueueDeclareAsync(firstQueue, true, false, false, null, cancellationToken: ct);
        await using var publisher = new RabbitMqPublisher(broker, topology);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var id = Guid.NewGuid();
        var cargoId = Guid.NewGuid();
        var message = OutboxMessage.FromEvent(new IntegrationEvent<CargoChanged>(id, key, 1, cargoId, 1,
            DateTimeOffset.UtcNow, id, id, new(cargoId, scenario.Shipper, CargoState.Published)));
        await services.GetRequiredService<PostgresUnitOfWork>().ExecuteAsync(async token =>
        {
            await services.GetRequiredService<PostgresOutbox>().AppendAsync(message, token);
            return true;
        }, ct);
        var dispatcher = new OutboxDispatcher(host.Services.GetRequiredService<PostgresOutboxStore>(), publisher,
            new() { RetryBaseDelay = TimeSpan.FromMilliseconds(10), RetryMaxDelay = TimeSpan.FromMilliseconds(10) },
            TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
        bool restored = false;
        try
        {
            Assert.Equal(1, await dispatcher.DispatchOnceAsync(ct));
            Assert.Equal(0L, await PublishedAsync());
            await NotifyAsync();

            await channel.QueueDeclareAsync(secondQueue, true, false, false, null, cancellationToken: ct);
            restored = true;
            await channel.QueueBindAsync(secondQueue, options.Exchange, key, cancellationToken: ct);
            await channel.QueueUnbindAsync(secondQueue, options.Exchange, key, cancellationToken: ct);
            Assert.Equal(1, await dispatcher.DispatchOnceAsync(ct));
            Assert.Equal(1L, await PublishedAsync());
            await NotifyAsync();
            await ReadAsync(secondQueue);

            Assert.Equal(1L, await fixture.Database.ScalarAsync<long>(
                "SELECT count(*) FROM notifications.notifications WHERE event_id=$1", id));
            Assert.Equal(1L, await fixture.Database.ScalarAsync<long>(
                "SELECT count(*) FROM platform.inbox WHERE event_id=$1", id));
        }
        finally
        {
            await channel.QueueDeleteAsync(firstQueue, false, false, cancellationToken: CancellationToken.None);
            if (restored)
                await channel.QueueDeleteAsync(secondQueue, false, false, cancellationToken: CancellationToken.None);
        }

        async Task NotifyAsync()
        {
            var received = await ReadAsync(firstQueue);
            await services.GetRequiredService<NotificationDelivery>().ProcessAsync(key, id, received.Body, ct);
        }

        async Task<BasicGetResult> ReadAsync(string queue)
        {
            var received = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(queue, autoAck: true, ct));
            Assert.Equal(id.ToString("D"), received.BasicProperties.MessageId);
            Assert.Equal(key, received.BasicProperties.Type);
            return received;
        }

        Task<long> PublishedAsync() => fixture.Database.ScalarAsync<long>(
            "SELECT count(*) FROM platform.outbox WHERE message_id=$1 AND published_at IS NOT NULL", id);
    }

    [A06BrokerFact]
    public async Task OutboxPublishesToHostedConsumerAndRedeliveryIsRecordedOnce()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        await using var host = await A06Host.StartAsync(scenario, builder =>
        {
            builder.Configuration["RabbitMq:Uri"] = Environment.GetEnvironmentVariable(A06BrokerFactAttribute.RabbitVariable);
            builder.Services.AddRabbitMqMessaging(builder.Configuration.GetSection("RabbitMq"),
                new((NotificationDelivery.Consumer, NotificationDelivery.Bindings)))
                .AddNotificationsConsumer();
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var connection = await host.Services.GetRequiredService<RabbitMqConnection>().GetAsync(ct);
        string queue = "waycargo." + NotificationDelivery.Consumer;
        while (true)
        {
            await using var probe = await connection.CreateChannelAsync(cancellationToken: ct);
            try
            {
                if ((await probe.QueueDeclarePassiveAsync(queue, ct)).ConsumerCount > 0) break;
            }
            catch (OperationInterruptedException error) when (error.ShutdownReason?.ReplyCode == 404)
            {
                // Hosted consumer is still declaring its bindings.
            }
            await Task.Delay(20, ct);
        }

        var message = A06PostgresTests.DocumentEvent(scenario.Shipper);
        var sentinel = A06PostgresTests.DocumentEvent(scenario.Shipper);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<PostgresUnitOfWork>().ExecuteAsync(async token =>
            {
                await services.GetRequiredService<PostgresOutbox>().AppendAsync(message, token);
                return true;
            }, ct);
        }
        var publisher = host.Services.GetRequiredService<IMessagePublisher>();
        var dispatcher = new OutboxDispatcher(host.Services.GetRequiredService<PostgresOutboxStore>(), publisher, new(), TimeProvider.System,
            NullLogger<OutboxDispatcher>.Instance);
        Assert.Equal(1, await dispatcher.DispatchOnceAsync(ct));
        await publisher.PublishAsync(message, ct);
        await publisher.PublishAsync(sentinel, ct);
        while (await fixture.Database.ScalarAsync<long>(
            "SELECT count(*) FROM notifications.notifications WHERE event_id=$1", sentinel.MessageId) == 0)
            await Task.Delay(20, ct);

        Assert.Equal(1L, await fixture.Database.ScalarAsync<long>(
            "SELECT count(*) FROM notifications.notifications WHERE event_id=$1", message.MessageId));
        Assert.Equal(1L, await fixture.Database.ScalarAsync<long>(
            "SELECT count(*) FROM platform.inbox WHERE event_id=$1 AND consumer=$2", message.MessageId, NotificationDelivery.Consumer));
        Assert.Equal(1L, await fixture.Database.ScalarAsync<long>(
            "SELECT count(*) FROM platform.outbox WHERE message_id=$1 AND published_at IS NOT NULL", message.MessageId));
    }
}
