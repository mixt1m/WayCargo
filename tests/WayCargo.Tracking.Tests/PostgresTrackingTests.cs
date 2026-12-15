using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Tracking.Application;
using WayCargo.Tracking.Presentation;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Tracking.Tests;

public sealed class PostgresTrackingTests
{
    [TrackingPostgresFact]
    public async Task BatchHistoryAndLatestEnforceAccessWindowAndValidateTheWireFormat()
    {
        await using var host = await TrackingHost.StartAsync();
        var ports = host.Ports;
        var endpoint = $"/api/v1/trips/{ports.TripId}/gps/batches";
        var first = GpsValidationTests.Sample(host.Clock.Now.AddSeconds(-10));
        var delayed = GpsValidationTests.Sample(host.Clock.Now.AddSeconds(-15));
        var privateSample = GpsValidationTests.Sample(ports.ConfirmedAt.AddSeconds(-1));
        var future = GpsValidationTests.Sample(host.Clock.Now.AddSeconds(1));
        var send = new GpsBatch([first, delayed, privateSample, first]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(null, send)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(ports.Shipper, send)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(Guid.NewGuid(), send)).StatusCode);
        using (var malformed = await host.SendAsync(HttpMethod.Post, endpoint, ports.Driver,
            new StringContent("""{"samples":[{"latitude":55}]}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        }
        using (var response = await Post(ports.Driver, send))
        {
            Assert.Equal(new GpsReceipt(3, 1), await response.Content.ReadFromJsonAsync<GpsReceipt>(WireJson.Options));
        }
        using (var response = await Post(ports.Driver, send))
        {
            Assert.Equal(new GpsReceipt(0, 4), await response.Content.ReadFromJsonAsync<GpsReceipt>(WireJson.Options));
        }
        var latest = $"/api/v1/orders/{ports.OrderId}/tracking/latest";
        var history = $"/api/v1/orders/{ports.OrderId}/tracking/history";
        Assert.Equal(HttpStatusCode.NotFound, (await Get(latest, Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(latest.Replace(ports.OrderId.ToString(),
            Guid.NewGuid().ToString(), StringComparison.Ordinal), ports.Shipper)).StatusCode);
        using (var result = await Get(latest, ports.Shipper))
        {
            Assert.True(result.Headers.CacheControl!.NoStore);
            var position = (await result.Content.ReadFromJsonAsync<LatestPosition>(WireJson.Options))!;
            Assert.Equal(first.ClientSampleId, position.Position!.ClientSampleId);
            Assert.Equal(first.RecordedAt, position.Position.RecordedAt);
            Assert.Equal(host.Clock.Now, position.Position.ReceivedAt);
            Assert.False(position.IsStale);
        }
        using (var page = await Get(history + "?limit=1", ports.Shipper))
        {
            var data = (await page.Content.ReadFromJsonAsync<TrackingHttp.HistoryPage>(WireJson.Options))!;
            Assert.Equal(first.ClientSampleId, Assert.Single(data.Items).ClientSampleId);
            using var next = await Get(history + $"?limit=1&cursor={data.NextCursor}", ports.Shipper);
            var rest = (await next.Content.ReadFromJsonAsync<TrackingHttp.HistoryPage>(WireJson.Options))!;
            Assert.Equal(delayed.ClientSampleId, Assert.Single(rest.Items).ClientSampleId);
            Assert.Null(rest.NextCursor);
        }
        await Post(ports.Driver, new([future]));
        using (var result = await Get(latest, ports.Shipper))
        {
            Assert.Equal(first.ClientSampleId,
                (await result.Content.ReadFromJsonAsync<LatestPosition>(WireJson.Options))!.Position!.ClientSampleId);
        }
        host.Clock.Now = future.RecordedAt.AddSeconds(60);
        using (var result = await Get(latest, ports.Shipper))
        {
            var position = (await result.Content.ReadFromJsonAsync<LatestPosition>(WireJson.Options))!;
            Assert.Equal(future.ClientSampleId, position.Position!.ClientSampleId);
            Assert.False(position.IsStale);
        }
        host.Clock.Now = host.Clock.Now.AddSeconds(1);
        using (var result = await Get(latest, ports.Shipper))
        {
            Assert.True((await result.Content.ReadFromJsonAsync<LatestPosition>(WireJson.Options))!.IsStale);
        }

        ports.OrderOpen = false;
        Assert.Equal(HttpStatusCode.NotFound, (await Get(latest, ports.Shipper)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(history, ports.Shipper)).StatusCode);
        ports.Active = false;
        Assert.Equal(HttpStatusCode.Conflict, (await Post(ports.Driver, send)).StatusCode);
        ports.Enabled = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(ports.Driver, send)).StatusCode);

        using var document = JsonDocument.Parse(await host.Client.GetStringAsync("/openapi/v1.json"));
        var operation = document.RootElement.GetProperty("paths").GetProperty("/api/v1/trips/{tripId}/gps/batches")
            .GetProperty("post");
        Assert.True(operation.GetProperty("security")[0].TryGetProperty("Bearer", out _));
        Assert.True(operation.GetProperty("requestBody").GetProperty("content").GetProperty("application/json")
            .TryGetProperty("example", out _));
        Assert.Contains("\"maxItems\": 100", document.RootElement.GetRawText(), StringComparison.Ordinal);

        Task<HttpResponseMessage> Post(Guid? actor, GpsBatch batch) => host.SendAsync(HttpMethod.Post, endpoint, actor,
            JsonContent.Create(batch, options: WireJson.Options));
        Task<HttpResponseMessage> Get(string path, Guid actor) => host.SendAsync(HttpMethod.Get, path, actor);
    }

    [TrackingPostgresFact]
    public async Task LatestFallsBackToNewestHistoryInsideTheOrderWindow()
    {
        await using var host = await TrackingHost.StartAsync();
        var ports = host.Ports;
        var now = host.Clock.Now;
        var boundary = now.AddSeconds(-30);
        ports.VisibleUntil = boundary;
        await host.Store.AppendAsync(ports.TripId,
            [GpsValidationTests.Sample(ports.ConfirmedAt.AddSeconds(-1)), GpsValidationTests.Sample(boundary.AddSeconds(-1)),
                GpsValidationTests.Sample(boundary), GpsValidationTests.Sample(boundary), GpsValidationTests.Sample(now)],
            now, default);
        var eligible = await host.Store.HistoryAsync(ports.TripId, new Window(ports.ConfirmedAt, boundary),
            null, 3, default);
        Assert.Equal(3, eligible.Count);
        Assert.Equal(boundary, eligible[0].RecordedAt);
        Assert.True(eligible[0].Id > eligible[1].Id);
        var url = $"/api/v1/orders/{ports.OrderId}/tracking/latest";
        using (var result = await host.SendAsync(HttpMethod.Get, url, ports.Shipper))
        {
            var snapshot = (await result.Content.ReadFromJsonAsync<LatestPosition>(WireJson.Options))!;
            Assert.Equal(eligible[0], snapshot.Position);
        }

        ports.VisibleUntil = ports.ConfirmedAt.AddSeconds(1);
        using (var result = await host.SendAsync(HttpMethod.Get, url, ports.Shipper))
        {
            Assert.Null((await result.Content.ReadFromJsonAsync<LatestPosition>(WireJson.Options))!.Position);
        }
    }

    [TrackingPostgresFact]
    public async Task IntakeCapsBodySizeAndRatePerDriver()
    {
        await using var host = await TrackingHost.StartAsync(new() { BatchesPerMinute = 6 });
        var path = $"/api/v1/trips/{host.Ports.TripId}/gps/batches";
        using (var large = await host.SendAsync(HttpMethod.Post, path, host.Ports.Driver,
            new StringContent(new string(' ', 32 * 1024 + 1), Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        }
        var batch = new GpsBatch([GpsValidationTests.Sample(host.Clock.Now)]);
        for (var index = 0; index < 5; index++)
        {
            using var accepted = await host.SendAsync(HttpMethod.Post, path, host.Ports.Driver,
                JsonContent.Create(batch, options: WireJson.Options));
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        using var rejected = await host.SendAsync(HttpMethod.Post, path, host.Ports.Driver,
            JsonContent.Create(batch, options: WireJson.Options));
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.NotNull(rejected.Headers.RetryAfter);
        using var another = await host.SendAsync(HttpMethod.Post, path, Guid.NewGuid(),
            JsonContent.Create(batch, options: WireJson.Options));
        Assert.Equal(HttpStatusCode.NotFound, another.StatusCode);
    }

    [TrackingPostgresFact]
    public async Task ConcurrentBatchesKeepOneCopyAndSelectNewestByTimestampThenId()
    {
        await using var host = await TrackingHost.StartAsync();
        var now = host.Clock.Now;
        var trip = host.Ports.TripId;
        var shared = GpsValidationTests.Sample(now.AddSeconds(-1));
        var newer = GpsValidationTests.Sample(now);
        var tied = GpsValidationTests.Sample(now);
        var writes = await Task.WhenAll(
            host.Store.AppendAsync(trip, [shared, newer], now, default),
            host.Store.AppendAsync(trip, [tied, shared], now, default));
        Assert.Equal(3, writes.Sum());
        Assert.Equal(0, await host.Store.AppendAsync(trip, [shared with { RecordedAt = now }], now, default));
        var window = new Window(now.AddMinutes(-1), now);
        var history = await host.Store.HistoryAsync(trip, window, null, 100, default);
        Assert.Equal(3, history.Count);
        Assert.True(history[0].Id > history[1].Id);
        Assert.Equal(now, history[0].RecordedAt);
        Assert.Equal(history[0], await host.Store.LatestAsync(trip, window, default));
        await host.Store.AppendAsync(trip, [GpsValidationTests.Sample(now.AddSeconds(-20))], now, default);
        Assert.Equal(history[0], await host.Store.LatestAsync(trip, window, default));
    }

    [TrackingPostgresFact]
    public async Task WorkerAutomaticallyDeletesExpiredHistoryAndLatest()
    {
        await using var host = await TrackingHost.StartAsync(new() { CleanupIntervalSeconds = 1 }, cleanup: true);
        var now = host.Clock.Now;
        var expiredTrip = host.Ports.TripId;
        var liveTrip = Guid.NewGuid();
        var cutoff = now.AddDays(-30);
        await host.Store.AppendAsync(expiredTrip, [GpsValidationTests.Sample(cutoff.AddSeconds(-1))], now, default);
        await host.Store.AppendAsync(liveTrip, [GpsValidationTests.Sample(cutoff)], now, default);
        var all = new Window(now.AddYears(-1), now);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (await host.Store.LatestAsync(expiredTrip, all, timeout.Token) is not null)
        {
            await Task.Delay(100, timeout.Token);
        }
        Assert.Empty(await host.Store.HistoryAsync(expiredTrip, all, null, 100, timeout.Token));
        Assert.Equal(cutoff, (await host.Store.LatestAsync(liveTrip, all, timeout.Token))?.RecordedAt);
        Assert.Equal(cutoff, Assert.Single(await host.Store.HistoryAsync(liveTrip, all, null, 100, timeout.Token)).RecordedAt);
    }

    [TrackingPostgresFact]
    public async Task SignalRResubscribesWithLatestAndRevokesAlreadyConnectedClients()
    {
        await using var host = await TrackingHost.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var ports = host.Ports;
        var subscriptions = host.App.Services.GetRequiredService<TrackingSubscriptions>();
        var now = host.Clock.Now;
        var previous = GpsValidationTests.Sample(now.AddSeconds(-1));
        var current = GpsValidationTests.Sample(now);
        await host.Store.AppendAsync(ports.TripId, [previous], now, ct);
        using (var stranger = await Subscribe(Guid.NewGuid()))
        {
            Assert.Contains("NotFound", (await ReadAsync(stranger, 3, ct)).GetProperty("error").GetString());
        }
        using (var first = await Subscribe(ports.Shipper))
        {
            await AssertSample(first, previous);
        }
        await host.Store.AppendAsync(ports.TripId, [current], now, ct);
        using (var resumed = await Subscribe(ports.Shipper))
        {
            await AssertSample(resumed, current);
            host.Clock.Now = now.AddSeconds(61);
            var stale = await ReadAsync(resumed, 2, ct);
            Assert.True(stale.GetProperty("item").GetProperty("isStale").GetBoolean());
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ports.PolicyPending = pending;
            await pending.Task.WaitAsync(ct);
            ports.OrderOpen = false;
            subscriptions.Observe(new OrderChanged(ports.OrderId, Guid.Empty, Guid.Empty, ports.TripId,
                ports.Driver, ports.Shipper, OrderState.Closed));
            Assert.False((await ReadAsync(resumed, 3, ct)).TryGetProperty("error", out _));
            ports.PolicyPending = null;
        }
        using (var closed = await Subscribe(ports.Shipper))
        {
            Assert.Contains("NotFound", (await ReadAsync(closed, 3, ct)).GetProperty("error").GetString());
        }
        ports.OrderOpen = true;
        using (var blocked = await Subscribe(ports.Shipper))
        {
            await AssertSample(blocked, current);
            ports.Enabled = false;
            subscriptions.Observe(new UserSuspended(ports.Driver));
            Assert.False((await ReadAsync(blocked, 3, ct)).TryGetProperty("error", out _));
        }
        ports.Enabled = true;
        using (var completed = await Subscribe(ports.Shipper))
        {
            await AssertSample(completed, current);
            ports.Active = false;
            subscriptions.Observe(new TripChanged(ports.TripId, Guid.Empty, ports.Driver, TripState.Completed, 1));
            Assert.False((await ReadAsync(completed, 3, ct)).TryGetProperty("error", out _));
        }
        ports.Active = true;
        using var unavailable = await Subscribe(ports.Shipper);
        await AssertSample(unavailable, current);
        ports.PolicyUnavailable = true;
        Assert.Contains("Unavailable", (await ReadAsync(unavailable, 3, ct)).GetProperty("error").GetString());

        async Task<ClientWebSocket> Subscribe(Guid actor)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", $"Test {actor}");
            var address = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/hubs/tracking" }.Uri;
            await socket.ConnectAsync(address, ct);
            await SendAsync(socket, """{"protocol":"json","version":1}""", ct);
            Assert.Empty((await ReadAsync(socket, 0, ct)).EnumerateObject());
            await SendAsync(socket, $$"""{"type":4,"invocationId":"1","target":"WatchOrder","arguments":["{{ports.OrderId}}"]}""", ct);
            return socket;
        }

        async Task AssertSample(ClientWebSocket socket, GpsSample sample)
        {
            var message = await ReadAsync(socket, 2, ct);
            var position = message.GetProperty("item").GetProperty("position");
            Assert.Equal(sample.ClientSampleId, position.GetProperty("clientSampleId").GetGuid());
            Assert.Equal(JsonValueKind.String, position.GetProperty("id").ValueKind);
        }
    }

    private static Task SendAsync(ClientWebSocket socket, string message, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(message + "\u001e")), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonElement> ReadAsync(ClientWebSocket socket, int expectedType, CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (true)
        {
            using var frame = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                Assert.Equal(WebSocketMessageType.Text, result.MessageType);
                frame.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            foreach (var text in Encoding.UTF8.GetString(frame.ToArray()).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
            {
                using var message = JsonDocument.Parse(text);
                if (message.RootElement.TryGetProperty("type", out var type) && type.GetInt32() == 6)
                {
                    continue;
                }
                Assert.Equal(expectedType, message.RootElement.TryGetProperty("type", out type) ? type.GetInt32() : 0);
                return message.RootElement.Clone();
            }
        }
    }
}
