using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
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
    public async Task OutboxPublishesToHostedConsumerAndRedeliveryIsRecordedOnce()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.Orders);
        await using var host = await A06Host.StartAsync(scenario, builder =>
        {
            builder.Configuration["RabbitMq:Uri"] = Environment.GetEnvironmentVariable(A06BrokerFactAttribute.RabbitVariable);
            builder.Services.AddRabbitMqMessaging(builder.Configuration.GetSection("RabbitMq"))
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
