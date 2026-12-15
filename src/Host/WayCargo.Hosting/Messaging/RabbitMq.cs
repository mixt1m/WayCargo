using System.Globalization;
using System.Text;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

using WayCargo.BuildingBlocks.Application;

using WayCargo.BuildingBlocks.Persistence.Messaging;

namespace WayCargo.Hosting.Messaging;

public sealed class RabbitMqOptions
{
    public string Uri { get; set; } = "amqp://guest:guest@localhost:5672/";
    public string Exchange { get; set; } = IntegrationEvent<IIntegrationEventPayload>.Exchange;
    public string ClientName { get; set; } = "waycargo";
    public ushort Prefetch { get; set; } = 16;
    // Deliveries of one message, including the first, before it moves to the consumer's DLQ.
    public int MaxDeliveries { get; set; } = 5;
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    public void Validate()
    {
        if (!System.Uri.TryCreate(Uri, UriKind.Absolute, out var uri) || uri.Scheme is not ("amqp" or "amqps") ||
            string.IsNullOrWhiteSpace(Exchange) || Prefetch == 0 || MaxDeliveries < 1 ||
            RetryDelay <= TimeSpan.Zero || RetryDelay > TimeSpan.FromDays(1))
        {
            throw new InvalidOperationException("RabbitMQ options are out of range.");
        }
    }
}

// Shares one connection per process. Channels are created per publisher or consumer.
public sealed class RabbitMqConnection(RabbitMqOptions options) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IConnection? _connection;
    private volatile bool _recovering;

    public RabbitMqOptions Options => options;
    public bool HasConnected => _connection is not null;
    public bool IsOpen => !_recovering && _connection is { IsOpen: true };

    public async Task<IConnection> GetAsync(CancellationToken ct)
    {
        // The client owns recovery of both the connection and the registered consumers.
        // Creating a channel during recovery can fail; disposing this connection loses its subscriptions.
        if (_connection is { } existing)
        {
            return existing;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_connection is { } current)
            {
                return current;
            }

            options.Validate();
            var factory = new ConnectionFactory
            {
                Uri = new Uri(options.Uri),
                ClientProvidedName = options.ClientName,
                AutomaticRecoveryEnabled = true
            };
            var connection = await factory.CreateConnectionAsync(ct);
            connection.ConnectionShutdownAsync += (_, _) =>
            {
                _recovering = true;
                return Task.CompletedTask;
            };
            connection.RecoverySucceededAsync += (_, _) =>
            {
                _recovering = false;
                return Task.CompletedTask;
            };
            _connection = connection;
            return connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeclareExchangeAsync(IChannel channel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(channel);
        await channel.ExchangeDeclareAsync(options.Exchange, ExchangeType.Topic, durable: true, autoDelete: false,
            arguments: null, passive: false, noWait: false, cancellationToken: ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        _gate.Dispose();
    }
}

// One mandatory, confirmed publish per required subscriber. Retries reuse the original event ID.
public sealed class RabbitMqPublisher(RabbitMqConnection connection, BrokerTopology topology) : IMessagePublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChannel? _channel;
    public bool IsAvailable => !connection.HasConnected || connection.IsOpen;

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        await _gate.WaitAsync(ct);
        try
        {
            var recipients = topology.RequiredRecipients(message.RoutingKey);
            var channel = await ChannelAsync(ct);
            var properties = new BasicProperties
            {
                MessageId = message.MessageId.ToString("D"),
                CorrelationId = message.CorrelationId?.ToString("D"),
                Type = message.RoutingKey,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent
            };
            var body = Encoding.UTF8.GetBytes(message.Body);
            foreach (var recipient in recipients)
                await channel.BasicPublishAsync(string.Empty, BrokerTopology.QueueName(recipient),
                    mandatory: true, properties, body, ct);
        }
        catch
        {
            await ResetAsync();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IChannel> ChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true } open)
        {
            return open;
        }

        await ResetAsync();
        var rabbit = await connection.GetAsync(ct);
        _channel = await rabbit.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        return _channel;
    }

    private async Task ResetAsync()
    {
        if (_channel is { } channel)
        {
            _channel = null;
            await channel.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync();
        _gate.Dispose();
    }
}

public sealed record ReceivedMessage(string RoutingKey, string? MessageId, byte[] Body, int Delivery);

// One durable queue per consumer group. Name is stable and unique across the platform.
public sealed record ConsumerSubscription(string Name, IReadOnlyList<string> Bindings, ushort MaxConcurrency,
    Func<ReceivedMessage, CancellationToken, Task> Handle)
{
    public string Queue => BrokerTopology.QueueName(Name);
    public string RetryQueue => Queue + ".retry";
    public string DeadLetterQueue => Queue + ".dlq";
}

// Acknowledges after the handler returns. A failed delivery is parked in the retry
// queue for RetryDelay and then redelivered; after MaxDeliveries it goes to the DLQ.
public sealed partial class RabbitMqConsumer(RabbitMqConnection connection, ILogger<RabbitMqConsumer> logger)
{
    public const string DeliveryHeader = "x-waycargo-delivery";

    public async Task RunResilientAsync(ConsumerSubscription subscription, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunAsync(subscription, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                LogSubscriptionFailed(logger, subscription.Name, exception.GetType().Name);
            }
            catch (OperationInterruptedException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    public async Task RunAsync(ConsumerSubscription subscription, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (subscription.MaxConcurrency == 0 || subscription.Bindings.Count == 0 ||
            !OutboxRoutingName(subscription.Name))
        {
            throw new ArgumentException("The subscription needs a name, bindings and concurrency.", nameof(subscription));
        }

        var options = connection.Options;
        var rabbit = await connection.GetAsync(ct);
        await using var channel = await rabbit.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true,
            consumerDispatchConcurrency: subscription.MaxConcurrency), ct);
        await DeclareAsync(channel, subscription.Name, subscription.Bindings, ct);
        await channel.BasicQosAsync(0, Math.Max(options.Prefetch, subscription.MaxConcurrency), false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        var unregistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.UnregisteredAsync += (_, _) =>
        {
            unregistered.TrySetResult();
            return Task.CompletedTask;
        };
        consumer.ReceivedAsync += (_, delivery) => HandleAsync(channel, subscription, delivery, ct);
        string tag = await channel.BasicConsumeAsync(subscription.Queue, autoAck: false, consumer, ct);
        try
        {
            await unregistered.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try
            {
                if (channel.IsOpen)
                    await channel.BasicCancelAsync(tag, noWait: false, CancellationToken.None);
            }
            catch (AlreadyClosedException) { }
        }
    }

    public async Task DeclareAsync(string name, IReadOnlyList<string> bindings, CancellationToken ct)
    {
        if (!OutboxRoutingName(name) || bindings.Count == 0)
        {
            throw new ArgumentException("The subscription needs a name and bindings.");
        }

        var rabbit = await connection.GetAsync(ct);
        await using var channel = await rabbit.CreateChannelAsync(cancellationToken: ct);
        await DeclareAsync(channel, name, bindings, ct);
    }

    private async Task DeclareAsync(IChannel channel, string name, IReadOnlyList<string> bindings, CancellationToken ct)
    {
        var options = connection.Options;
        await connection.DeclareExchangeAsync(channel, ct);
        string queue = BrokerTopology.QueueName(name);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: null, cancellationToken: ct);
        await channel.QueueDeclareAsync(queue + ".retry", durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = string.Empty,
                ["x-dead-letter-routing-key"] = queue,
                ["x-message-ttl"] = (long)options.RetryDelay.TotalMilliseconds
            }, cancellationToken: ct);
        await channel.QueueDeclareAsync(queue + ".dlq", durable: true, exclusive: false,
            autoDelete: false, arguments: null, cancellationToken: ct);
        foreach (string binding in bindings)
        {
            await channel.QueueBindAsync(queue, options.Exchange, binding, arguments: null,
                cancellationToken: ct);
        }
    }

    private async Task HandleAsync(IChannel channel, ConsumerSubscription subscription, BasicDeliverEventArgs delivery,
        CancellationToken ct)
    {
        int attempt = ReadDelivery(delivery.BasicProperties.Headers) + 1;
        var message = new ReceivedMessage(delivery.BasicProperties.Type ?? delivery.RoutingKey,
            delivery.BasicProperties.MessageId, delivery.Body.ToArray(), attempt);
        try
        {
            await subscription.Handle(message, ct);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await RequeueAsync(channel, delivery.DeliveryTag);
            return;
        }
        catch (AlreadyClosedException) when (!channel.IsOpen)
        {
            // Closing the channel returns outstanding, unacknowledged deliveries to the broker.
            return;
        }
        catch (Exception exception)
        {
            LogHandlerFailed(logger, subscription.Name, message.MessageId, attempt, exception.GetType().Name);
        }

        string target = attempt >= connection.Options.MaxDeliveries ? subscription.DeadLetterQueue : subscription.RetryQueue;
        try
        {
            var properties = new BasicProperties(delivery.BasicProperties)
            {
                Headers = new Dictionary<string, object?>(delivery.BasicProperties.Headers ?? new Dictionary<string, object?>())
                {
                    [DeliveryHeader] = attempt
                },
                Type = message.RoutingKey,
                DeliveryMode = DeliveryModes.Persistent
            };
            await channel.BasicPublishAsync(string.Empty, target, mandatory: true, properties, message.Body,
                CancellationToken.None);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogParkFailed(logger, subscription.Name, message.MessageId, exception.GetType().Name);
            await RequeueAsync(channel, delivery.DeliveryTag);
        }
    }

    private static async Task RequeueAsync(IChannel channel, ulong tag)
    {
        try { await channel.BasicNackAsync(tag, multiple: false, requeue: true, CancellationToken.None); }
        catch (AlreadyClosedException) { }
    }

    private static int ReadDelivery(IDictionary<string, object?>? headers)
    {
        if (headers is null || !headers.TryGetValue(DeliveryHeader, out object? value))
        {
            return 0;
        }

        return value switch
        {
            int number => number,
            long number => (int)Math.Clamp(number, 0, int.MaxValue),
            byte[] text when int.TryParse(Encoding.UTF8.GetString(text), NumberStyles.None,
                CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => 0
        };
    }

    private static bool OutboxRoutingName(string name) => name is { Length: > 0 and <= 100 } &&
        name.All(character => character is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.');

    [LoggerMessage(LogLevel.Warning, "Consumer {Consumer} failed message {MessageId} on delivery {Delivery}: {Error}.")]
    private static partial void LogHandlerFailed(ILogger logger, string consumer, string? messageId, int delivery,
        string error);

    [LoggerMessage(LogLevel.Warning, "Consumer {Consumer} will retry its subscription after {Error}.")]
    private static partial void LogSubscriptionFailed(ILogger logger, string consumer, string error);

    [LoggerMessage(LogLevel.Error, "Consumer {Consumer} could not park message {MessageId}: {Error}. It is requeued.")]
    private static partial void LogParkFailed(ILogger logger, string consumer, string? messageId, string error);
}
