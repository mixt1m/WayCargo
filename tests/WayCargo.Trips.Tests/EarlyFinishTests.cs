using System.Net;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Tests;

public sealed partial class PostgresTripsTests
{
    [TripsPostgresFact]
    public async Task LegacyEarlyStartCanFinishAndReleaseScheduleWithoutInventingStops()
    {
        await using var app = await StartAsync();
        var ports = app.Services.GetRequiredService<TestPorts>();
        await using var scope = app.Services.CreateAsyncScope();
        var availability = scope.ServiceProvider.GetRequiredService<ITripAvailabilityReader>();
        var database = app.Services.GetRequiredService<NpgsqlDataSource>();
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        var input = TripTests.Spec(ports.Vehicle, ports.Now.AddMinutes(30));
        using var created = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver, input, "create");
        var path = created.Headers.Location!.ToString();
        var draft = await ReadAsync(created, HttpStatusCode.Created);
        using var plannedResponse = await Post("plan", "plan", 1);
        var planned = await ReadAsync(plannedResponse, HttpStatusCode.OK);
        using var tooEarly = await Post("activate", "activate", 2);
        await ExpectConflict(tooEarly, ErrorCodes.TripDepartureNotReached);
        Assert.Equal(new TripAvailability(true, true),
            await availability.GetAsync(ports.Driver, ports.Vehicle, new(input.Departure, input.LatestEnd), default));

        // Simulate a historical record written by the old activation command.
        await using (var seed = database.CreateCommand("""
            UPDATE trips.trips SET state='Active',snapshot=jsonb_set(snapshot - 'completedAt' - 'finishedEarly',
                '{state}','"Active"') WHERE id=$1
            """))
        {
            seed.Parameters.Add(new NpgsqlParameter { Value = draft.Id });
            Assert.Equal(1, await seed.ExecuteNonQueryAsync());
        }
        await StatusAsync(client, HttpMethod.Post, path + "/finish-early", ports.Driver, (HttpStatusCode)428, "early");
        await StatusAsync(client, HttpMethod.Post, path + "/finish-early", ports.Driver, HttpStatusCode.PreconditionFailed, "early", 1);
        await StatusAsync(client, HttpMethod.Post, path + "/finish-early", ports.Other, HttpStatusCode.NotFound, "early", 2);
        using var markEarly = await Post($"stops/{planned.Plan!.Stops[0].Stop.Id}/complete", "mark", 2);
        Assert.Equal(HttpStatusCode.Conflict, markEarly.StatusCode);

        ports.OutstandingOrders = true;
        using var blocked = await Post("finish-early", "early", 2);
        await ExpectConflict(blocked, ErrorCodes.TripOrdersOutstanding);
        ports.OutstandingOrders = false;
        using var completedResponse = await Post("finish-early", "early", 2);
        var completed = await ReadAsync(completedResponse, HttpStatusCode.OK);
        Assert.Equal(TripState.Completed, completed.State);
        Assert.Equal(ports.Now, completed.CompletedAt);
        Assert.True(completed.FinishedEarly);
        Assert.Null(completed.Base);
        Assert.Equal(WireJson.Sha256(planned.Plan), WireJson.Sha256(completed.Plan));
        using var replay = await Post("finish-early", "early", 2);
        Assert.Equal(completedResponse.Headers.ETag, replay.Headers.ETag);
        Assert.Equal(WireJson.Sha256(completed), WireJson.Sha256(await ReadAsync(replay, HttpStatusCode.OK)));
        Assert.Equal(1, ports.RouteCalls);
        Assert.Equal(new TripAvailability(false, false),
            await availability.GetAsync(ports.Driver, ports.Vehicle, new(input.Departure, input.LatestEnd), default));

        using var next = await SendAsync(client, HttpMethod.Post, Trips, ports.Driver, input, "next");
        path = next.Headers.Location!.ToString();
        await ReadAsync(next, HttpStatusCode.Created);
        using var nextPlan = await Post("plan", "next-plan", 1);
        var future = await ReadAsync(nextPlan, HttpStatusCode.OK);
        var corrected = future.Input with { Departure = ports.Now };
        using var edit = await SendAsync(client, HttpMethod.Patch, path, ports.Driver, corrected, version: 2);
        var revised = await ReadAsync(edit, HttpStatusCode.OK);
        using var active = await Post("activate", "next-activate", revised.Version);
        Assert.Equal(TripState.Active, (await ReadAsync(active, HttpStatusCode.OK)).State);

        Task<HttpResponseMessage> Post(string action, string key, long version) =>
            SendAsync(client, HttpMethod.Post, path + "/" + action, ports.Driver, key: key, version: version);
    }

    private static async Task ExpectConflict(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
    }
}
