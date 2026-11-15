using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;

namespace WayCargo.Platform.Tests;

public sealed record SampleChanged(Guid SampleId, long Amount) : IIntegrationEventPayload;
public sealed record SampleResponse(Guid Id, long Version);

public sealed class PostgresPlatformTests(PlatformDatabase database) : IClassFixture<PlatformDatabase>
{
    [PostgresFact]
    public async Task CommitsOnSuccessAndRollsBackOnFailureOrDeclinedResult()
    {
        await database.ExecuteAsync("CREATE TABLE IF NOT EXISTS public.samples (id uuid PRIMARY KEY)");
        var unit = new PostgresUnitOfWork(database.DataSource);
        Guid committed = Guid.CreateVersion7(), declined = Guid.CreateVersion7(), failed = Guid.CreateVersion7();

        await unit.ExecuteAsync(ct => InsertAsync(unit, committed, ct), CancellationToken.None);
        bool kept = await unit.ExecuteAsync(async ct =>
        {
            await InsertAsync(unit, declined, ct);
            return false;
        }, result => result, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => unit.ExecuteAsync<bool>(async ct =>
        {
            await InsertAsync(unit, failed, ct);
            throw new InvalidOperationException("Synthetic failure after a write.");
        }, CancellationToken.None));

        Assert.False(kept);
        Assert.Null(unit.CurrentTransaction);
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT count(*) FROM public.samples WHERE id = $1", committed));
        Assert.Equal(0L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM public.samples WHERE id = ANY($1)", new[] { declined, failed }));
    }

    [PostgresFact]
    public async Task NestedExecutionJoinsTheOuterTransaction()
    {
        var unit = new PostgresUnitOfWork(database.DataSource);
        var outbox = new PostgresOutbox(unit);
        var message = Event("sample.changed.v1");

        await Assert.ThrowsAsync<TimeoutException>(() => unit.ExecuteAsync<bool>(async ct =>
        {
            var outer = unit.CurrentTransaction;
            await unit.ExecuteAsync(async inner =>
            {
                Assert.Same(outer, unit.CurrentTransaction);
                await outbox.AppendAsync(message, inner);
                return true;
            }, ct);
            throw new TimeoutException("The outer command fails after the inner write.");
        }, CancellationToken.None));

        Assert.Equal(0L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM platform.outbox WHERE message_id = $1", message.EventId));
    }

    [PostgresFact]
    public async Task DatabaseClockIsUtcAndWritesRequireTheSharedTransaction()
    {
        var unit = new PostgresUnitOfWork(database.DataSource);
        var now = await unit.DatabaseNowAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.Zero, now.Offset);
        Assert.InRange(now, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PostgresOutbox(unit).AppendAsync(Event("sample.changed.v1"), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PostgresInbox(unit).TryRecordAsync("tests", Guid.CreateVersion7(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PostgresIdempotencyStore(unit)
            .ReserveAsync<SampleResponse>(Key("hash"), CancellationToken.None));
    }

    [PostgresFact]
    public async Task IdempotencyReplaysTheStoredResultAndReleasesFailedReservations()
    {
        var unit = new PostgresUnitOfWork(database.DataSource);
        var store = new PostgresIdempotencyStore(unit);
        var key = Key("hash-a");
        var response = new SampleResponse(Guid.CreateVersion7(), long.MaxValue);

        // A failed command rolls back its reservation, so the key stays free.
        await Assert.ThrowsAsync<InvalidOperationException>(() => unit.ExecuteAsync<bool>(async ct =>
        {
            Assert.Null(await store.ReserveAsync<SampleResponse>(key, ct));
            throw new InvalidOperationException("Synthetic failure.");
        }, CancellationToken.None));
        Assert.Null(await store.FindAsync<SampleResponse>(key, CancellationToken.None));

        await unit.ExecuteAsync(async ct =>
        {
            Assert.Null(await store.ReserveAsync<SampleResponse>(key, ct));
            await store.CompleteAsync(key, response, ct);
            return true;
        }, CancellationToken.None);

        var replay = await unit.ExecuteAsync(ct => store.ReserveAsync<SampleResponse>(key, ct), CancellationToken.None);
        Assert.NotNull(replay);
        Assert.Equal("hash-a", replay.RequestHash);
        Assert.Equal(response, replay.Response);

        // The same key with another body is visible to the caller as a different hash.
        var other = await unit.ExecuteAsync(ct => store.ReserveAsync<SampleResponse>(key with { RequestHash = "hash-b" }, ct),
            CancellationToken.None);
        Assert.Equal("hash-a", other!.RequestHash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => unit.ExecuteAsync(async ct =>
        {
            await store.CompleteAsync(key, response, ct);
            return true;
        }, CancellationToken.None));
    }

    [PostgresFact]
    public async Task ConcurrentReservationWaitsForTheFirstCommandAndReplaysItsResult()
    {
        var key = Key("hash-c");
        var response = new SampleResponse(Guid.CreateVersion7(), 7);
        var first = new PostgresUnitOfWork(database.DataSource);
        var second = new PostgresUnitOfWork(database.DataSource);
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var winner = first.ExecuteAsync(async ct =>
        {
            Assert.Null(await new PostgresIdempotencyStore(first).ReserveAsync<SampleResponse>(key, ct));
            reserved.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            await new PostgresIdempotencyStore(first).CompleteAsync(key, response, ct);
            return true;
        }, CancellationToken.None);

        await reserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waiting = second.ExecuteAsync(ct => new PostgresIdempotencyStore(second).ReserveAsync<SampleResponse>(key, ct),
            CancellationToken.None);
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        release.SetResult();
        await winner;

        var replay = await waiting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(response, replay!.Response);
    }

    [PostgresFact]
    public async Task InboxRecordsEachEventOncePerConsumer()
    {
        var unit = new PostgresUnitOfWork(database.DataSource);
        var inbox = new PostgresInbox(unit);
        var eventId = Guid.CreateVersion7();

        Assert.True(await unit.ExecuteAsync(ct => inbox.TryRecordAsync("cards", eventId, ct), CancellationToken.None));
        Assert.False(await unit.ExecuteAsync(ct => inbox.TryRecordAsync("cards", eventId, ct), CancellationToken.None));
        Assert.True(await unit.ExecuteAsync(ct => inbox.TryRecordAsync("notifications", eventId, ct), CancellationToken.None));

        // A rolled-back effect also rolls back its inbox row, so redelivery is processed.
        var retried = Guid.CreateVersion7();
        await Assert.ThrowsAsync<InvalidOperationException>(() => unit.ExecuteAsync<bool>(async ct =>
        {
            Assert.True(await inbox.TryRecordAsync("cards", retried, ct));
            throw new InvalidOperationException("Synthetic effect failure.");
        }, CancellationToken.None));
        Assert.True(await unit.ExecuteAsync(ct => inbox.TryRecordAsync("cards", retried, ct), CancellationToken.None));
    }

    [PostgresFact]
    public async Task DispatcherPublishesInOrderRetriesWithBackoffAndKeepsDeadLetters()
    {
        await database.ExecuteAsync("TRUNCATE platform.outbox");
        var unit = new PostgresUnitOfWork(database.DataSource);
        var outbox = new PostgresOutbox(unit);
        var messages = Enumerable.Range(0, 3).Select(_ => Event("sample.changed.v1")).ToArray();
        await unit.ExecuteAsync(async ct =>
        {
            foreach (var message in messages)
            {
                await outbox.AppendAsync(message, ct);
            }

            return true;
        }, CancellationToken.None);

        var publisher = new RecordingPublisher { FailId = messages[1].EventId };
        var options = new OutboxOptions { MaxAttempts = 2, RetryBaseDelay = TimeSpan.FromMilliseconds(1),
            RetryMaxDelay = TimeSpan.FromMilliseconds(1) };
        var dispatcher = Dispatcher(publisher, options);

        Assert.Equal(3, await dispatcher.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal([messages[0].EventId, messages[2].EventId], publisher.Published);
        Assert.Equal("{\"eventId\":", publisher.Bodies[0][..11]);
        await Task.Delay(50);
        Assert.Equal(1, await dispatcher.DispatchOnceAsync(CancellationToken.None));
        await Task.Delay(50);
        Assert.Equal(0, await dispatcher.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal("TimeoutException", await database.ScalarAsync<string>(
            "SELECT last_error FROM platform.outbox WHERE message_id = $1", messages[1].EventId));

        publisher.FailId = null;
        var store = new PostgresOutboxStore(database.DataSource);
        Assert.Equal(1, await store.ReplayDeadAsync(options.MaxAttempts, [messages[1].EventId], CancellationToken.None));
        Assert.Equal(1, await dispatcher.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(3, publisher.Published.Count);
        Assert.Equal(0L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM platform.outbox WHERE published_at IS NULL"));
    }

    [PostgresFact]
    public async Task ConcurrentDispatchersNeverClaimTheSameMessage()
    {
        await database.ExecuteAsync("TRUNCATE platform.outbox");
        var unit = new PostgresUnitOfWork(database.DataSource);
        var outbox = new PostgresOutbox(unit);
        await unit.ExecuteAsync(async ct =>
        {
            for (int index = 0; index < 50; index++)
            {
                await outbox.AppendAsync(Event("sample.changed.v1"), ct);
            }

            return true;
        }, CancellationToken.None);

        var publisher = new RecordingPublisher { Delay = TimeSpan.FromMilliseconds(5) };
        var options = new OutboxOptions { BatchSize = 10 };
        var dispatchers = Enumerable.Range(0, 4).Select(_ => Dispatcher(publisher, options)).ToArray();
        while (await database.ScalarAsync<long>("SELECT count(*) FROM platform.outbox WHERE published_at IS NULL") > 0)
        {
            await Task.WhenAll(dispatchers.Select(dispatcher => dispatcher.DispatchOnceAsync(CancellationToken.None)));
        }

        Assert.Equal(50, publisher.Published.Count);
        Assert.Equal(50, publisher.Published.Distinct().Count());
    }

    [PostgresFact]
    public async Task ExpiredLeaseMakesAClaimedMessageVisibleAgain()
    {
        await database.ExecuteAsync("TRUNCATE platform.outbox");
        var unit = new PostgresUnitOfWork(database.DataSource);
        var message = Event("sample.changed.v1");
        await unit.ExecuteAsync(async ct =>
        {
            await new PostgresOutbox(unit).AppendAsync(message, ct);
            return true;
        }, CancellationToken.None);

        var store = new PostgresOutboxStore(database.DataSource);
        var crashed = await store.ClaimAsync(Guid.CreateVersion7(), new() { Lease = TimeSpan.FromMilliseconds(50) },
            CancellationToken.None);
        Assert.Single(crashed);
        Assert.Empty(await store.ClaimAsync(Guid.CreateVersion7(), new(), CancellationToken.None));
        await Task.Delay(100);
        var recovered = await store.ClaimAsync(Guid.CreateVersion7(), new(), CancellationToken.None);
        Assert.Equal(message.EventId, Assert.Single(recovered).Message.MessageId);
        Assert.Equal(2, recovered[0].Attempts);
    }

    private OutboxDispatcher Dispatcher(IMessagePublisher publisher, OutboxOptions options) =>
        new(new PostgresOutboxStore(database.DataSource), publisher, options, TimeProvider.System,
            NullLogger<OutboxDispatcher>.Instance);

    private static IntegrationEvent<SampleChanged> Event(string type)
    {
        var id = Guid.CreateVersion7();
        return new(Guid.CreateVersion7(), type, 1, id, 1, DateTimeOffset.UtcNow, id, id,
            new(id, 9_007_199_254_740_993));
    }

    private static IdempotencyKey Key(string hash) => new(Guid.CreateVersion7(), "tests.sample", "key-1", hash);

    private static async Task<bool> InsertAsync(PostgresUnitOfWork unit, Guid id, CancellationToken ct)
    {
        await using var command = unit.CreateCommand("INSERT INTO public.samples (id) VALUES ($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await command.ExecuteNonQueryAsync(ct);
        return true;
    }
}

internal sealed class RecordingPublisher : IMessagePublisher
{
    private readonly Lock _gate = new();

    public Guid? FailId { get; set; }
    public TimeSpan Delay { get; set; }
    public List<Guid> Published { get; } = [];
    public List<string> Bodies { get; } = [];

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, ct);
        }

        if (message.MessageId == FailId)
        {
            throw new TimeoutException("Synthetic broker timeout.");
        }

        lock (_gate)
        {
            Published.Add(message.MessageId);
            Bodies.Add(message.Body);
        }
    }
}
