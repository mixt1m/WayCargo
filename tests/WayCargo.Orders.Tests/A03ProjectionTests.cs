using System.Diagnostics;
using System.Text;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

using MongoDB.Bson;
using MongoDB.Driver;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Hosting.Messaging;
using WayCargo.Hosting.Projections;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Infrastructure;
using WayCargo.TestKit;

namespace WayCargo.Orders.Tests;

public sealed class A03FactAttribute : FactAttribute
{
    public const string MongoVariable = "WAYCARGO_TEST_MONGO";
    public const string RabbitVariable = "WAYCARGO_A03_TEST_RABBITMQ";
    public const string MongoContainer = "WAYCARGO_A03_MONGO_CONTAINER";
    public const string RabbitContainer = "WAYCARGO_A03_RABBIT_CONTAINER";

    public A03FactAttribute(bool brokerOutage = false)
    {
        string[] required = brokerOutage
            ? [PostgresFactAttribute.Variable, MongoVariable, RabbitVariable, MongoContainer, RabbitContainer]
            : [PostgresFactAttribute.Variable, MongoVariable];
        var missing = required.Where(variable => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable))).ToArray();
        if (missing.Length > 0) Skip = "Configure disposable test infrastructure with " + string.Join(", ", missing);
    }
}

public sealed class A03Database : IAsyncLifetime
{
    internal OrdersDatabase Orders { get; } = new();
    internal TestDatabase Database => Orders.Database;

    public async Task InitializeAsync()
    {
        await Orders.InitializeAsync();
        if (Database.Available)
            await Database.MigrateAsync(source => new CargoDbContext(TestDatabase.Configure<CargoDbContext>(source, CargoDbContext.Configure)));
    }

    public Task DisposeAsync() => Orders.DisposeAsync();
}

public sealed class A03ProjectionTests(A03Database fixture) : IClassFixture<A03Database>
{
    private const string Queue = "waycargo." + ProjectionDelivery.Consumer;

    [A03Fact]
    public async Task ProjectsConcurrentRevisionsTombstonesAndHistoryAndResumesRebuild()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        using var host = CreateHost();
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = services.GetRequiredService<IMongoDatabase>();
        try
        {
            var models = services.GetRequiredService<MongoReadModels>();
            await models.EnsureIndexesAsync(ct);
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            var expired = Guid.NewGuid();
            var ends = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).AddDays(1);
            await SeedCargoAsync(first, ends, ct);
            await SeedCargoAsync(second, ends, ct);
            await SeedCargoAsync(expired, ends.AddDays(-2), ct);
            var firstEvent = CargoEvent(first, 1, CargoState.Published, CargoEventTypes.Published);
            var delivery = services.GetRequiredService<ProjectionDelivery>();
            await delivery.ProcessAsync(Message(firstEvent), ct);
            var card = Assert.Single(await models.ListCargoAsync(null, 10, ct));
            Assert.Equal(250.25m, card.Card!.PriceAmount);
            Assert.Equal(DateTimeKind.Utc, card.Card.ExpiresAtUtc.Kind);
            var cards = database.GetCollection<BsonDocument>(MongoReadModels.CargoCollection);
            var bson = await cards.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync(ct);
            Assert.Equal(BsonBinarySubType.UuidStandard, bson["_id"].AsBsonBinaryData.SubType);
            Assert.Equal(BsonType.Int64, bson["version"].BsonType);
            Assert.Equal(BsonType.Decimal128, bson["card"]["price"].BsonType);
            Assert.Equal(new[] { "_id", "card", "version" }, bson.Names.Order(StringComparer.Ordinal));
            Assert.DoesNotContain("private", bson.ToJson(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("owner", bson.ToJson(), StringComparison.OrdinalIgnoreCase);

            var source = new HeldCargoSource(services.GetRequiredService<ICargoCardProjectionSource>(), first);
            var heldDelivery = new ProjectionDelivery(models, source, services.GetRequiredService<IOrderHistoryProjectionSource>(),
                TimeProvider.System);
            var oldWrite = heldDelivery.ProcessAsync(Message(firstEvent), ct);
            await source.Captured.Task.WaitAsync(ct);
            try
            {
                await SetCargoAsync(first, 2, CargoState.Published, 490.55m, ct);
                var revised = Message(CargoEvent(first, 2, CargoState.Published, CargoEventTypes.Revised));
                await Task.WhenAll(delivery.ProcessAsync(revised, ct), delivery.ProcessAsync(revised, ct));
            }
            finally
            {
                source.Resume.TrySetResult();
            }
            await oldWrite;
            var latest = Assert.Single(await models.ListCargoAsync(null, 10, ct));
            Assert.Equal(2, latest.Version);
            Assert.Equal(490.55m, latest.Card!.PriceAmount);

            await delivery.ProcessAsync(Message(CargoEvent(second, 1, CargoState.Published, CargoEventTypes.Published)), ct);
            await delivery.ProcessAsync(Message(CargoEvent(expired, 1, CargoState.Published, CargoEventTypes.Published)), ct);
            var pageOne = Assert.Single(await models.ListCargoAsync(null, 1, ct));
            var pageTwo = Assert.Single(await models.ListCargoAsync(new(pageOne.Card!.ExpiresAtUtc, pageOne.Id), 1, ct));
            Assert.NotEqual(pageOne.Id, pageTwo.Id);
            Assert.Empty(await models.ListCargoAsync(new(pageTwo.Card!.ExpiresAtUtc, pageTwo.Id), 1, ct));

            await SetCargoAsync(first, 3, CargoState.Cancelled, 490.55m, ct);
            var cancelled = Message(CargoEvent(first, 3, CargoState.Cancelled, CargoEventTypes.Cancelled));
            await delivery.ProcessAsync(cancelled, ct);
            await delivery.ProcessAsync(Message(firstEvent), ct);
            Assert.Equal(second, Assert.Single(await models.ListCargoAsync(null, 10, ct)).Id);
            var tombstone = await cards.Find(new BsonDocument("_id", new BsonBinaryData(first, GuidRepresentation.Standard))).SingleAsync(ct);
            Assert.Equal(3, tombstone["version"].AsInt64);
            Assert.False(tombstone.Contains("card"));

            await using var scenario = await Scenario.CreateAsync(fixture.Orders);
            var (order, _, _) = await PostgresOrderLifecycleTests.Prepare(scenario);
            var cancelledOrder = await PostgresOrderLifecycleTests.Move(scenario, order, order.DriverId, OrderState.Cancelled,
                reason: "private cancellation reason");
            var finalOrderEvent = await ReadOrderEventAsync(cancelledOrder.Id, OrdersEventTypes.OrderCancelled);
            await Task.WhenAll(delivery.ProcessAsync(finalOrderEvent, ct), delivery.ProcessAsync(finalOrderEvent, ct));
            await delivery.ProcessAsync(await ReadOrderEventAsync(order.Id, OrdersEventTypes.OrderConfirmed), ct);
            var firstHistory = Assert.Single(await models.ListOrderHistoryAsync(order.Id, 0, 1, ct));
            var lastHistory = Assert.Single(await models.ListOrderHistoryAsync(order.Id, firstHistory.Version, 1, ct));
            Assert.Equal(OrderState.Confirmed, firstHistory.State);
            Assert.Equal(OrderState.Cancelled, lastHistory.State);
            var historyCollection = database.GetCollection<BsonDocument>(MongoReadModels.HistoryCollection);
            var row = await historyCollection.Find(new BsonDocument("_id", lastHistory.Id)).SingleAsync(ct);
            Assert.Equal(new[] { "_id", "occurredAt", "orderId", "state", "version" }, row.Names.Order(StringComparer.Ordinal));
            using var cardIndexes = await cards.Indexes.ListAsync(ct);
            Assert.Contains(await cardIndexes.ToListAsync(ct), x => x["name"] == "published_expiry_id" && x.Contains("partialFilterExpression"));
            using var historyIndexes = await historyCollection.Indexes.ListAsync(ct);
            Assert.Contains(await historyIndexes.ToListAsync(ct), x => x["name"] == "order_version" && x["unique"].AsBoolean);

            await database.DropCollectionAsync(MongoReadModels.CargoCollection, ct);
            await database.DropCollectionAsync(MongoReadModels.HistoryCollection, ct);
            await models.EnsureIndexesAsync(ct);
            var run = Guid.NewGuid();
            Assert.False(await services.GetRequiredService<ProjectionRebuild>().RunBatchAsync(run, ct));
            await SetCargoAsync(second, 2, CargoState.Cancelled, 250.25m, ct);
            await delivery.ProcessAsync(Message(CargoEvent(second, 2, CargoState.Cancelled, CargoEventTypes.Cancelled)), ct);
            bool done = false;
            for (int attempt = 0; attempt < 10 && !done; attempt++)
            {
                await using var resumed = host.Services.CreateAsyncScope();
                done = await resumed.ServiceProvider.GetRequiredService<ProjectionRebuild>().RunBatchAsync(run, ct);
            }
            Assert.True(done);
            Assert.DoesNotContain(await models.ListCargoAsync(null, 10, ct), x => x.Id == first || x.Id == second || x.Id == expired);
            Assert.Equal(new[] { firstHistory, lastHistory }, await models.ListOrderHistoryAsync(order.Id, 0, 10, ct));
        }
        finally { await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName); }
    }

    [A03Fact(brokerOutage: true)]
    public async Task BrokerRedeliversAfterMongoWriteAndRecoversFromStorageAndBrokerOutages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        using var host = CreateHost(broker: true);
        var services = host.Services;
        var database = services.GetRequiredService<IMongoDatabase>();
        var models = services.GetRequiredService<MongoReadModels>();
        var connection = services.GetRequiredService<RabbitMqConnection>();
        var publisher = services.GetRequiredService<IMessagePublisher>();
        var consumer = services.GetRequiredService<RabbitMqConsumer>();
        var ends = DateTimeOffset.UtcNow.AddDays(1);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var injected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var faultStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? faultRun = null;
        bool hostStarted = false;
        try
        {
            await DeleteQueuesAsync(connection, ct);
            await models.EnsureIndexesAsync(ct);
            await SeedCargoAsync(first, ends, ct);
            var message = CargoEvent(first, 1, CargoState.Published, CargoEventTypes.Published);
            await consumer.DeclareAsync(ProjectionDelivery.Consumer, ProjectionDelivery.Bindings, ct);
            await using (var scope = services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<PostgresUnitOfWork>().ExecuteAsync(async token =>
                {
                    await scope.ServiceProvider.GetRequiredService<PostgresOutbox>().AppendAsync(message, token);
                    return true;
                }, ct);
            }
            var dispatcher = new OutboxDispatcher(services.GetRequiredService<PostgresOutboxStore>(), publisher, new(),
                TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
            Assert.True(await dispatcher.DispatchOnceAsync(ct) > 0);
            await WaitForQueueAsync(connection, Queue, queue => queue.ConsumerCount == 0 && queue.MessageCount == 1, ct);

            faultRun = consumer.RunAsync(new(ProjectionDelivery.Consumer, ProjectionDelivery.Bindings, 1,
                async (received, token) =>
                {
                    await using var scope = services.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<ProjectionDelivery>().ProcessAsync(received, token);
                    if (received.MessageId != message.MessageId.ToString("D")) return;
                    if (received.Delivery == 1)
                    {
                        injected.TrySetResult();
                        throw new IOException("Synthetic failure after MongoDB write and before ack.");
                    }
                    retried.TrySetResult();
                }), faultStop.Token);
            await WaitForQueueAsync(connection, Queue, queue => queue.ConsumerCount == 1, ct);
            await injected.Task.WaitAsync(ct);
            await retried.Task.WaitAsync(ct);
            Assert.Equal(first, Assert.Single(await models.ListCargoAsync(null, 10, ct)).Id);
            Assert.Equal(0L, await fixture.Database.ScalarAsync<long>(
                "SELECT count(*) FROM platform.inbox WHERE event_id=$1", message.MessageId));
            await faultStop.CancelAsync();
            await faultRun;

            await host.StartAsync(ct);
            hostStarted = true;
            await WaitForQueueAsync(connection, Queue, queue => queue.ConsumerCount == 1, ct);
            await SeedCargoAsync(second, ends, ct);
            await DockerAsync("pause", A03FactAttribute.MongoContainer, ct);
            try
            {
                await publisher.PublishAsync(CargoEvent(second, 1, CargoState.Published, CargoEventTypes.Published), ct);
                await WaitForQueueAsync(connection, Queue + ".dlq", queue => queue.MessageCount == 1, ct);
            }
            finally { await DockerAsync("unpause", A03FactAttribute.MongoContainer, CancellationToken.None); }
            var replay = services.GetRequiredService<ProjectionDeadLetterReplay>();
            Assert.True(await replay.ReplayOneAsync(ct));
            Assert.False(await replay.ReplayOneAsync(ct));
            await WaitUntilAsync(async () => (await models.ListCargoAsync(null, 10, ct)).Any(x => x.Id == second), ct);

            await SeedCargoAsync(third, ends, ct);
            var open = await connection.GetAsync(ct);
            await DockerAsync("stop", A03FactAttribute.RabbitContainer, ct);
            try
            {
                await WaitUntilAsync(() => Task.FromResult(!open.IsOpen), ct);
                await Assert.ThrowsAnyAsync<Exception>(() => publisher.PublishAsync(
                    CargoEvent(third, 1, CargoState.Published, CargoEventTypes.Published), ct));
            }
            finally { await DockerAsync("start", A03FactAttribute.RabbitContainer, CancellationToken.None); }
            var thirdEvent = CargoEvent(third, 1, CargoState.Published, CargoEventTypes.Published);
            await WaitForQueueAsync(connection, Queue, queue => queue.ConsumerCount == 1, ct);
            await publisher.PublishAsync(thirdEvent, ct);
            await WaitUntilAsync(async () => (await models.ListCargoAsync(null, 10, ct)).Any(x => x.Id == third), ct);
        }
        finally
        {
            await faultStop.CancelAsync();
            if (faultRun is not null) await faultRun;
            if (hostStarted) await host.StopAsync();
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    private IHost CreateHost(bool broker = false)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(fixture.Database.DataSource);
        builder.Services.AddCargoModule(builder.Configuration);
        builder.Services.AddOrdersModule(builder.Configuration);
        builder.Configuration["Mongo:ConnectionString"] = Environment.GetEnvironmentVariable(A03FactAttribute.MongoVariable);
        builder.Configuration["Mongo:Database"] = "waycargo_a03_" + Guid.NewGuid().ToString("N");
        builder.Configuration["Mongo:OperationTimeout"] = "00:00:01";
        builder.Services.AddMongoProjections(builder.Configuration.GetSection("Mongo"));
        if (broker)
        {
            builder.Configuration["RabbitMq:Uri"] = Environment.GetEnvironmentVariable(A03FactAttribute.RabbitVariable);
            builder.Configuration["RabbitMq:MaxDeliveries"] = "2";
            builder.Configuration["RabbitMq:RetryDelay"] = "00:00:00.500";
            builder.Services.AddRabbitMqMessaging(builder.Configuration.GetSection("RabbitMq"),
                new((ProjectionDelivery.Consumer, ProjectionDelivery.Bindings))).AddMongoProjectionConsumer();
        }
        return builder.Build();
    }

    private async Task SeedCargoAsync(Guid id, DateTimeOffset expires, CancellationToken ct)
    {
        await using var command = fixture.Database.DataSource.CreateCommand("""
            INSERT INTO cargo.listings (id, owner_id, version, state, title, description,
                pickup_location, pickup_address, pickup_locality, pickup_time_zone, pickup_start, pickup_end,
                pickup_service_seconds, delivery_location, delivery_address, delivery_locality, delivery_time_zone,
                delivery_start, delivery_end, delivery_service_seconds, price_amount, price_currency, total_mass_kg,
                total_volume_m3, piece_count, created_at, updated_at, published_at, expires_at)
            VALUES ($1, $2, 1, 'Published', 'private title', 'private notes',
                ST_SetSRID(ST_MakePoint(37, 55), 4326), 'private pickup', 'Synthetic pickup locality', 'UTC',
                $3::timestamptz - interval '3 hour', $3 - interval '2 hour', 60,
                ST_SetSRID(ST_MakePoint(39, 56), 4326), 'private delivery', 'Synthetic delivery locality', 'UTC',
                $3 - interval '1 hour', $3, 60, 250.25, 'RUB', 30.5, 1.25, 1,
                now() - interval '3 day', now() - interval '3 day', now() - interval '3 day', $3)
            """);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(expires);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task SetCargoAsync(Guid id, long version, CargoState state, decimal price, CancellationToken ct)
    {
        await using var command = fixture.Database.DataSource.CreateCommand(
            "UPDATE cargo.listings SET version=$2,state=$3,price_amount=$4 WHERE id=$1");
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(version);
        command.Parameters.AddWithValue(state.ToString());
        command.Parameters.AddWithValue(price);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
    }

    private static OutboxMessage CargoEvent(Guid id, long version, CargoState state, string type) =>
        OutboxMessage.FromEvent(new IntegrationEvent<CargoChanged>(Guid.NewGuid(), type, 1, id, version,
            DateTimeOffset.UtcNow, Guid.NewGuid(), Guid.NewGuid(), new(id, Guid.NewGuid(), state)));

    private static ReceivedMessage Message(OutboxMessage message) =>
        new(message.RoutingKey, message.MessageId.ToString("D"), Encoding.UTF8.GetBytes(message.Body), 1);

    private async Task<ReceivedMessage> ReadOrderEventAsync(Guid orderId, string type)
    {
        Guid eventId = await fixture.Database.ScalarAsync<Guid>(
            "SELECT message_id FROM platform.outbox WHERE aggregate_id=$1 AND routing_key=$2", orderId, type);
        Assert.NotEqual(Guid.Empty, eventId);
        string? body = await fixture.Database.ScalarAsync<string>("SELECT body FROM platform.outbox WHERE message_id=$1", eventId);
        return new(type, eventId.ToString("D"), Encoding.UTF8.GetBytes(Assert.IsType<string>(body)), 1);
    }

    private static async Task DeleteQueuesAsync(RabbitMqConnection connection, CancellationToken ct)
    {
        var broker = await connection.GetAsync(ct);
        foreach (string queue in new[] { Queue, Queue + ".retry", Queue + ".dlq" })
        {
            await using var channel = await broker.CreateChannelAsync(cancellationToken: ct);
            await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false, cancellationToken: ct);
        }
    }

    private static Task WaitForQueueAsync(RabbitMqConnection connection, string name, Func<QueueDeclareOk, bool> condition,
        CancellationToken ct) => WaitUntilAsync(async () =>
    {
        try
        {
            var broker = await connection.GetAsync(ct);
            await using var channel = await broker.CreateChannelAsync(cancellationToken: ct);
            return condition(await channel.QueueDeclarePassiveAsync(name, ct));
        }
        catch (OperationInterruptedException) { return false; }
        catch (BrokerUnreachableException) { return false; }
    }, ct);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        while (!await condition()) await Task.Delay(50, ct);
    }

    private static async Task DockerAsync(string action, string variable, CancellationToken ct)
    {
        var start = new ProcessStartInfo("docker") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(action);
        start.ArgumentList.Add(Environment.GetEnvironmentVariable(variable)!);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync(ct);
        Assert.Equal(0, process.ExitCode);
    }

    private sealed class HeldCargoSource(ICargoCardProjectionSource source, Guid id) : ICargoCardProjectionSource
    {
        public TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CargoCardRevision?> FindAsync(Guid key, CancellationToken ct)
        {
            var snapshot = await source.FindAsync(key, ct);
            if (key == id)
            {
                Captured.TrySetResult();
                await Resume.Task.WaitAsync(ct);
            }
            return snapshot;
        }

        public Task<IReadOnlyList<CargoCardRevision>> ScanAsync(Guid? after, int limit, CancellationToken ct) =>
            source.ScanAsync(after, limit, ct);
    }
}
