using System.Collections.Concurrent;
using System.Text;

using Microsoft.Extensions.Logging.Abstractions;

using RabbitMQ.Client.Exceptions;

using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.Hosting.Messaging;

namespace WayCargo.Platform.Tests;

public sealed class RabbitMqFactAttribute : FactAttribute
{
    public const string Variable = "WAYCARGO_TEST_RABBITMQ";

    public RabbitMqFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"Set {Variable} to an amqp:// URI of a disposable RabbitMQ broker.";
        }
    }
}

public sealed class RabbitMqTests
{
    [Fact]
    public async Task CancellingSubscriptionRetryCompletesNormally()
    {
        await using var connection = new RabbitMqConnection(new());
        var consumer = new RabbitMqConsumer(connection, NullLogger<RabbitMqConsumer>.Instance);
        using var stop = new CancellationTokenSource();
        var run = consumer.RunResilientAsync(new("test", [], 1, (_, _) => Task.CompletedTask), stop.Token);
        Assert.False(run.IsCompleted);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [RabbitMqFact]
    public async Task StoppingConsumerRequeuesAnUnfinishedDelivery()
    {
        await using var connection = Connect();
        var consumer = new RabbitMqConsumer(connection, NullLogger<RabbitMqConsumer>.Instance);
        string name = "shutdown-" + Guid.NewGuid().ToString("N");
        var message = Message("sample.shutdown.v1");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await consumer.DeclareAsync(name, [message.RoutingKey], CancellationToken.None);
        await using var publisher = new RabbitMqPublisher(connection, new((name, [message.RoutingKey])));
        using var stop = new CancellationTokenSource();
        var subscription = new ConsumerSubscription(name, [message.RoutingKey], 1, async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        var run = consumer.RunResilientAsync(subscription, stop.Token);
        try
        {
            await publisher.PublishAsync(message, CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(15));
        }
        var rabbit = await connection.GetAsync(CancellationToken.None);
        await using var channel = await rabbit.CreateChannelAsync();
        string queue = subscription.Queue;
        var delivery = await channel.BasicGetAsync(queue, autoAck: true);
        Assert.NotNull(delivery);
        Assert.True(delivery.Redelivered);
        Assert.Equal(message.MessageId.ToString("D"), delivery.BasicProperties.MessageId);
        Assert.Equal(0u, await channel.MessageCountAsync(queue + ".retry"));
        Assert.Equal(0u, await channel.MessageCountAsync(queue + ".dlq"));
    }

    [RabbitMqFact]
    public async Task UnroutableMessageFailsSoTheOutboxKeepsIt()
    {
        await using var connection = Connect();
        const string key = "nobody.listens.v1";
        await using var publisher = new RabbitMqPublisher(connection, new(("missing-" + Guid.NewGuid().ToString("N"), [key])));

        await Assert.ThrowsAnyAsync<RabbitMQClientException>(() => publisher.PublishAsync(
            Message(key), CancellationToken.None));
    }

    [RabbitMqFact]
    public async Task ConsumerAcknowledgesAfterHandlingAndParksFailuresInTheDeadLetterQueue()
    {
        await using var connection = Connect();
        var consumer = new RabbitMqConsumer(connection, NullLogger<RabbitMqConsumer>.Instance);
        string name = "tests-" + Guid.NewGuid().ToString("N");
        ConcurrentQueue<ReceivedMessage> received = new();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poison = Message("sample.poison.v1");
        var good = Message("sample.changed.v1");
        await using var publisher = new RabbitMqPublisher(connection, new((name, [poison.RoutingKey, good.RoutingKey])));

        // The consumer binds its queue only after declaring the retry and dead-letter queues, so the test binds it
        // first: a message published in between would otherwise miss the queue.
        string queue = "waycargo." + name;
        var rabbit = await connection.GetAsync(CancellationToken.None);
        await using var channel = await rabbit.CreateChannelAsync();
        await connection.DeclareExchangeAsync(channel, CancellationToken.None);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: null);
        await channel.QueueBindAsync(queue, "waycargo.tests.v1", "sample.*.v1");
        try
        {
            using var stop = new CancellationTokenSource();
            var run = consumer.RunAsync(new(name, ["sample.*.v1"], 1, (message, _) =>
            {
                received.Enqueue(message);
                if (message.MessageId == poison.MessageId.ToString("D"))
                {
                    if (message.Delivery == 2)
                    {
                        done.TrySetResult();
                    }

                    throw new InvalidOperationException("Synthetic handler failure.");
                }

                return Task.CompletedTask;
            }), stop.Token);

            await WaitForQueueAsync(connection, queue + ".dlq");
            await publisher.PublishAsync(good, CancellationToken.None);
            await publisher.PublishAsync(poison, CancellationToken.None);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Task.Delay(300);
            await stop.CancelAsync();
            await run;

            Assert.Single(received, message => message.MessageId == good.MessageId.ToString("D"));
            Assert.Equal([1, 2], received.Where(message => message.MessageId == poison.MessageId.ToString("D"))
                .Select(message => message.Delivery));
            Assert.Equal(good.Body, Encoding.UTF8.GetString(received.First().Body));
            Assert.Equal(1u, await channel.MessageCountAsync(queue + ".dlq"));
            Assert.Equal(0u, await channel.MessageCountAsync(queue));
        }
        finally
        {
            foreach (string suffix in new[] { "", ".retry", ".dlq" })
            {
                await channel.QueueDeleteAsync(queue + suffix, ifUnused: false, ifEmpty: false);
            }
        }
    }

    private static RabbitMqConnection Connect() => new(new RabbitMqOptions
    {
        Uri = Environment.GetEnvironmentVariable(RabbitMqFactAttribute.Variable)!,
        Exchange = "waycargo.tests.v1",
        MaxDeliveries = 2,
        RetryDelay = TimeSpan.FromMilliseconds(200)
    });

    private static async Task WaitForQueueAsync(RabbitMqConnection connection, string queue)
    {
        var rabbit = await connection.GetAsync(CancellationToken.None);
        for (int attempt = 0; attempt < 100; attempt++)
        {
            await using var channel = await rabbit.CreateChannelAsync();
            try
            {
                await channel.QueueDeclarePassiveAsync(queue);
                return;
            }
            catch (OperationInterruptedException)
            {
                await Task.Delay(100);
            }
        }

        throw new TimeoutException("The consumer queue was not declared.");
    }

    private static OutboxMessage Message(string routingKey)
    {
        var id = Guid.CreateVersion7();
        return new(id, routingKey, null, null, id, $$"""{"eventId":"{{id}}"}""");
    }
}
