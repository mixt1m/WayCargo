using System.Collections.Immutable;
using System.Net;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.TestKit;

namespace WayCargo.Cargo.Tests;

public sealed class PostgresCargoTests(CargoDatabase fixture) : IClassFixture<CargoDatabase>
{
    private TestDatabase Database => fixture.Database;

    [PostgresFact]
    public async Task CreatingCalculatesExactVolumeAndReplaysTheSameRequest()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        string key = Guid.NewGuid().ToString();

        using var created = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper, Forms.Boxes(), key);
        var cargo = await Json.ReadAsync(created, HttpStatusCode.Created);
        Assert.Equal($"/api/v1/cargo/{Json.Id(cargo)}", created.Headers.Location?.AbsolutePath);
        Assert.Equal("\"1\"", created.Headers.ETag?.Tag);
        Assert.Equal("Draft", Json.Text(cargo, "state"));
        Assert.Equal("3.456", Json.Text(cargo, "totalVolumeM3"));
        Assert.Equal("1000", Json.Text(cargo, "totalMassKg"));
        Assert.Equal(4, cargo.GetProperty("pieceCount").GetInt32());
        var group = cargo.GetProperty("groups")[0];
        Assert.Equal("0.864", Json.Text(group, "volumeM3"));
        Assert.Equal(4, group.GetProperty("pieceIds").GetArrayLength());
        Assert.Equal("18000.00", cargo.GetProperty("price").GetProperty("amount").GetString());

        using var replay = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper, Forms.Boxes(), key);
        Assert.Equal(Json.Id(cargo), Json.Id(await Json.ReadAsync(replay, HttpStatusCode.Created)));
        using var reused = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper,
            Forms.Boxes(Forms.Box(quantity: 2)), key);
        await Json.ProblemAsync(reused, HttpStatusCode.Conflict, ErrorCodes.StateConflict);
        Assert.Equal(1L, await Database.ScalarAsync<long>("SELECT count(*) FROM cargo.listings WHERE owner_id = $1",
            shipper));

        var titles = await host.InTransactionAsync((services, ct) =>
            services.GetRequiredService<ICargoTitleReader>().GetAsync([Json.Id(cargo), Guid.CreateVersion7()], ct));
        Assert.Equal(cargo.GetProperty("title").GetString(), Assert.Single(titles).Value);

        // A cargo in draft is invisible to planning.
        Assert.Null(await host.InTransactionAsync((services, ct) =>
            services.GetRequiredService<ICargoReadService>().GetAsync(Json.Id(cargo), ReadMode.Snapshot, ct)));
        using var stored = await host.SendAsync(HttpMethod.Get, $"/api/v1/cargo/{Json.Id(cargo)}", shipper);
        Assert.Equal(cargo.ToString(), (await Json.ReadAsync(stored, HttpStatusCode.OK)).ToString());
    }

    [PostgresFact]
    public async Task CreatingChecksTheActorAndTheForm()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var shipper = host.Actors.Add(BusinessRole.Shipper);

        using var anonymous = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", null, Forms.Boxes(), "k1");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var wrongRole = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", driver, Forms.Boxes(), "k2");
        await Json.ProblemAsync(wrongRole, HttpStatusCode.Forbidden, ErrorCodes.Forbidden);
        using var noKey = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper, Forms.Boxes());
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);

        var invalid = Forms.Boxes(Forms.Box(mass: "0.0001"), Forms.Box(quantity: 0)) with
        {
            Price = new(0m, "RUB")
        };
        using var rejected = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper, invalid, "k3");
        var problem = await Json.ReadAsync(rejected, HttpStatusCode.UnprocessableEntity);
        var errors = problem.GetProperty("errors");
        Assert.True(errors.TryGetProperty("groups[0].massKg", out _), problem.ToString());
        Assert.True(errors.TryGetProperty("groups[1].quantity", out _), problem.ToString());
        Assert.True(errors.TryGetProperty("price", out _), problem.ToString());

        // Expansion is refused before allocating 501 place IDs.
        using var tooMany = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper,
            Forms.Boxes(Forms.Box(quantity: 500), Forms.Box(quantity: 1)), "k4");
        await Json.ProblemAsync(tooMany, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "groups");
        using var foreignGroup = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper,
            Forms.Boxes(Forms.Box(id: Guid.CreateVersion7())), "k5");
        await Json.ProblemAsync(foreignGroup, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "groups");
        using var malformed = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper,
            """{"title":"x","price":{"amount":18000,"currency":"RUB"}}""", "k6");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        host.Actors.Suspend(shipper);
        using var suspended = await host.SendAsync(HttpMethod.Post, "/api/v1/cargo", shipper, Forms.Boxes(), "k7");
        await Json.ProblemAsync(suspended, HttpStatusCode.Forbidden, ErrorCodes.AccountSuspended);
    }

    [PostgresFact]
    public async Task EditingKeepsGroupAndPlaceIdsAndRequiresTheVersion()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var cargo = await host.CreateAsync(shipper);
        var group = cargo.GetProperty("groups")[0];
        var groupId = group.GetProperty("id").GetGuid();
        var pieceIds = group.GetProperty("pieceIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();
        string path = $"/api/v1/cargo/{Json.Id(cargo)}";
        object patch = new { groups = new[] { Forms.Box(quantity: 6, id: groupId) }, title = "Шесть паллет" };

        using var missing = await host.SendAsync(HttpMethod.Patch, path, shipper, patch);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        using var stale = await host.SendAsync(HttpMethod.Patch, path, shipper, patch, ifMatch: "\"7\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var unknownMember = await host.SendAsync(HttpMethod.Patch, path, shipper, new { state = "Published" },
            ifMatch: "\"1\"");
        Assert.Equal(HttpStatusCode.BadRequest, unknownMember.StatusCode);
        using var stranger = await host.SendAsync(HttpMethod.Patch, path, host.Actors.Add(BusinessRole.Shipper), patch,
            ifMatch: "\"1\"");
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);

        using var revised = await host.SendAsync(HttpMethod.Patch, path, shipper, patch, ifMatch: "\"1\"");
        var after = await Json.ReadAsync(revised, HttpStatusCode.OK);
        Assert.Equal("2", Json.Text(after, "version"));
        Assert.Equal("Шесть паллет", Json.Text(after, "title"));
        var newGroup = after.GetProperty("groups")[0];
        Assert.Equal(groupId, newGroup.GetProperty("id").GetGuid());
        var newIds = newGroup.GetProperty("pieceIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();
        Assert.Equal(6, newIds.Length);
        Assert.Equal(pieceIds, newIds[..4]);
        Assert.Equal("5.184", Json.Text(after, "totalVolumeM3"));

        // The same content again changes nothing and keeps the version.
        using var same = await host.SendAsync(HttpMethod.Patch, path, shipper, patch, ifMatch: "\"2\"");
        Assert.Equal("2", Json.Text(await Json.ReadAsync(same, HttpStatusCode.OK), "version"));
        Assert.Empty(host.Invalidations.Calls);
        Assert.Equal(0L, await Database.ScalarAsync<long>("SELECT count(*) FROM platform.outbox WHERE aggregate_id = $1",
            Json.Id(cargo)));
    }

    [PostgresFact]
    public async Task ConcurrentEditsOfOneVersionLetOnlyOneWin()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var cargo = await host.CreateAsync(shipper);
        string path = $"/api/v1/cargo/{Json.Id(cargo)}";
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(index =>
            host.SendAsync(HttpMethod.Patch, path, shipper, new { title = $"Вариант {index}" }, ifMatch: "\"1\"")));
        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.Equal(5, responses.Count(response => response.StatusCode == HttpStatusCode.PreconditionFailed));
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [PostgresFact]
    public async Task PublishedCargoIsShownToCarriersWithoutExactAddresses()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var otherShipper = host.Actors.Add(BusinessRole.Shipper);
        var cargo = await host.CreateAsync(shipper);
        string path = $"/api/v1/cargo/{Json.Id(cargo)}";

        using var hiddenDraft = await host.SendAsync(HttpMethod.Get, path, driver);
        Assert.Equal(HttpStatusCode.NotFound, hiddenDraft.StatusCode);

        var published = await host.PublishAsync(shipper, cargo);
        Assert.Equal("Published", Json.Text(published, "state"));
        Assert.Equal("2", Json.Text(published, "version"));
        Assert.Equal(Forms.Tomorrow.AddHours(4), published.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(1L, await Database.ScalarAsync<long>("""
            SELECT count(*) FROM platform.outbox WHERE routing_key = 'cargo.published.v1' AND aggregate_id = $1
              AND aggregate_version = 2
            """, Json.Id(cargo)));

        using var card = await host.SendAsync(HttpMethod.Get, path, driver);
        var view = await Json.ReadAsync(card, HttpStatusCode.OK);
        string text = view.ToString();
        Assert.DoesNotContain("Красная площадь", text, StringComparison.Ordinal);
        Assert.DoesNotContain("pieceIds", text, StringComparison.Ordinal);
        Assert.Equal("Москва", Json.Text(view.GetProperty("pickup"), "locality"));
        Assert.Equal(55.8, view.GetProperty("pickup").GetProperty("approximateLocation").GetProperty("latitude").GetDouble());
        Assert.Equal("\"2\"", card.Headers.ETag?.Tag);
        using var notForShippers = await host.SendAsync(HttpMethod.Get, path, otherShipper);
        Assert.Equal(HttpStatusCode.NotFound, notForShippers.StatusCode);

        using var list = await host.SendAsync(HttpMethod.Get, "/api/v1/cargo/published?limit=100", driver);
        var listItem = Assert.Single((await Json.ReadAsync(list, HttpStatusCode.OK)).GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == Json.Id(cargo));
        Assert.False(listItem.TryGetProperty("shipperDisplayName", out _));
        Assert.False(listItem.GetProperty("pickup").TryGetProperty("displayAddress", out _));
        Assert.False(listItem.TryGetProperty("contact", out _));
        using var shipperList = await host.SendAsync(HttpMethod.Get, "/api/v1/cargo/published", shipper);
        Assert.Equal(HttpStatusCode.Forbidden, shipperList.StatusCode);

        var snapshot = await host.InTransactionAsync((services, ct) =>
            services.GetRequiredService<ICargoReadService>().GetAsync(Json.Id(cargo), ReadMode.ForUpdate, ct));
        Assert.Equal(2, snapshot!.Version);
        Assert.Equal(4, snapshot.Pieces.Length);
        Assert.All(snapshot.Pieces, piece => Assert.Equal(0.864m, piece.VolumeM3));
        Assert.Equal(3.456m, snapshot.TotalVolumeM3);
        Assert.Equal("Москва, Красная площадь, 1", snapshot.Pickup.Place.DisplayAddress);
    }

    [PostgresFact]
    public async Task PublishedDetailsExposeSavedPlacesAndOnlyThePublicNameToActiveDrivers()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var unrelatedShipper = host.Actors.Add(BusinessRole.Shipper);
        var draft = await host.CreateAsync(shipper);
        string cargoPath = $"/api/v1/cargo/{Json.Id(draft)}";
        string detailsPath = cargoPath + "/published-details";
        string reviewsPath = detailsPath + "/reviews";
        using var hiddenDraft = await host.SendAsync(HttpMethod.Get, detailsPath, driver);
        Assert.Equal(HttpStatusCode.NotFound, hiddenDraft.StatusCode);
        using var draftReviews = await host.SendAsync(HttpMethod.Get, reviewsPath, driver);
        Assert.Equal(HttpStatusCode.NotFound, draftReviews.StatusCode);

        var published = await host.PublishAsync(shipper, draft);
        using var details = await host.SendAsync(HttpMethod.Get, detailsPath, driver);
        var view = await Json.ReadAsync(details, HttpStatusCode.OK);
        Assert.True(details.Headers.CacheControl is { Private: true, NoStore: true });
        Assert.Equal(Json.ETag(published), details.Headers.ETag?.Tag);
        Assert.Equal(CargoHost.ShipperName, Json.Text(view, "shipperDisplayName"));
        var savedGroup = Assert.Single(published.GetProperty("groups").EnumerateArray());
        var publicGroup = Assert.Single(view.GetProperty("cargo").GetProperty("groups").EnumerateArray());
        foreach (var field in new[] { "quantity", "size", "massKg", "allowedOrientations", "stackable", "maxTopMassKg", "requiredTemperature" })
            Assert.Equal(savedGroup.GetProperty(field).GetRawText(), publicGroup.GetProperty(field).GetRawText());
        foreach (string stop in new[] { "pickup", "delivery" })
        {
            var saved = published.GetProperty(stop);
            Assert.Equal(saved.GetProperty("place").GetRawText(), view.GetProperty(stop).GetRawText());
            Assert.Equal(saved.GetProperty("window").GetRawText(),
                view.GetProperty("cargo").GetProperty(stop).GetProperty("window").GetRawText());
        }
        Assert.DoesNotContain("phone", view.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("email", view.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(host.Invalidations.Calls);

        using var anonymous = await host.SendAsync(HttpMethod.Get, detailsPath, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var wrongRole = await host.SendAsync(HttpMethod.Get, detailsPath, unrelatedShipper);
        await Json.ProblemAsync(wrongRole, HttpStatusCode.NotFound, ErrorCodes.NotFound);
        var blockedDriver = host.Actors.Add(BusinessRole.Driver);
        host.Actors.Suspend(blockedDriver);
        using var blocked = await host.SendAsync(HttpMethod.Get, detailsPath, blockedDriver);
        await Json.ProblemAsync(blocked, HttpStatusCode.Forbidden, ErrorCodes.AccountSuspended);

        foreach (var (viewer, status) in new (Guid?, HttpStatusCode)[]
        {
            (null, HttpStatusCode.Unauthorized), (unrelatedShipper, HttpStatusCode.NotFound),
            (blockedDriver, HttpStatusCode.Forbidden), (driver, HttpStatusCode.OK)
        })
        {
            using var reviews = await host.SendAsync(HttpMethod.Get, reviewsPath, viewer);
            Assert.Equal(status, reviews.StatusCode);
        }

        using var cancelled = await host.SendAsync(HttpMethod.Post, cargoPath + "/cancel", shipper, key: "cancel",
            ifMatch: Json.ETag(published));
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        using var hidden = await host.SendAsync(HttpMethod.Get, detailsPath, driver);
        await Json.ProblemAsync(hidden, HttpStatusCode.NotFound, ErrorCodes.NotFound);
        using var hiddenReviews = await host.SendAsync(HttpMethod.Get, reviewsPath, driver);
        await Json.ProblemAsync(hiddenReviews, HttpStatusCode.NotFound, ErrorCodes.NotFound);
        using var owner = await host.SendAsync(HttpMethod.Get, cargoPath, shipper);
        Assert.Equal(published.GetProperty("pickup").GetRawText(),
            (await Json.ReadAsync(owner, HttpStatusCode.OK)).GetProperty("pickup").GetRawText());
    }

    [PostgresFact]
    public async Task EditingAndCancellingAPublishedCargoClosesItsApplications()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var cargo = await host.PublishAsync(shipper, await host.CreateAsync(shipper));
        string path = $"/api/v1/cargo/{Json.Id(cargo)}";

        using var repriced = await host.SendAsync(HttpMethod.Patch, path, shipper,
            new { price = new { amount = "19500.50", currency = "RUB" } }, ifMatch: "\"2\"");
        var revised = await Json.ReadAsync(repriced, HttpStatusCode.OK);
        Assert.Equal("3", Json.Text(revised, "version"));
        Assert.Equal(new Invalidation(Json.Id(cargo), 3, CargoReasons.Revised), Assert.Single(host.Invalidations.Calls));

        string key = Guid.NewGuid().ToString();
        using var cancelled = await host.SendAsync(HttpMethod.Post, $"{path}/cancel", shipper, key: key, ifMatch: "\"3\"");
        Assert.Equal("Cancelled", Json.Text(await Json.ReadAsync(cancelled, HttpStatusCode.OK), "state"));
        Assert.Equal(new Invalidation(Json.Id(cargo), 4, CargoReasons.Cancelled), host.Invalidations.Calls.Last());
        using var replay = await host.SendAsync(HttpMethod.Post, $"{path}/cancel", shipper, key: key, ifMatch: "\"3\"");
        Assert.Equal("4", Json.Text(await Json.ReadAsync(replay, HttpStatusCode.OK), "version"));
        using var again = await host.SendAsync(HttpMethod.Post, $"{path}/cancel", shipper, key: "other",
            ifMatch: "\"4\"");
        await Json.ProblemAsync(again, HttpStatusCode.Conflict, ErrorCodes.StateConflict);

        var events = await EventsAsync(Json.Id(cargo));
        Assert.Equal(["cargo.published.v1", "cargo.revised.v1", "cargo.cancelled.v1"], events);

        // The published terms remain readable after withdrawal.
        var snapshot = await host.InTransactionAsync((services, ct) =>
            services.GetRequiredService<ICargoReadService>().GetAsync(Json.Id(cargo), ReadMode.Snapshot, ct));
        Assert.Equal(CargoState.Cancelled, snapshot!.State);
        Assert.Equal(19500.50m, snapshot.OfferPrice.Amount);
    }

    [PostgresFact]
    public async Task AssignmentFollowsTheOrderAndRollsBackWithTheTransaction()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var cargo = await host.PublishAsync(shipper, await host.CreateAsync(shipper));
        var id = Json.Id(cargo);
        var order = Guid.CreateVersion7();

        await using (var outside = host.App.Services.CreateAsyncScope())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => outside.ServiceProvider
                .GetRequiredService<ICargoAssignmentPort>().AssignAsync(id, 2, order, CancellationToken.None));
        }

        var stale = await Assert.ThrowsAsync<ContractFailure>(() => Port((port, ct) => port.AssignAsync(id, 1, order, ct)));
        Assert.Equal(ErrorCodes.StaleVersion, stale.Code);

        // A failure later in the coordinator's transaction undoes the assignment and its event.
        await Assert.ThrowsAsync<TimeoutException>(() => Port(async (port, ct) =>
        {
            await port.AssignAsync(id, 2, order, ct);
            throw new TimeoutException();
        }));
        Assert.Equal("Published", await Database.ScalarAsync<string>("SELECT state FROM cargo.listings WHERE id = $1", id));

        await Port((port, ct) => port.AssignAsync(id, 2, order, ct));
        using var hidden = await host.SendAsync(HttpMethod.Get, $"/api/v1/cargo/{id}", driver);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var locked = await host.SendAsync(HttpMethod.Patch, $"/api/v1/cargo/{id}", shipper, new { title = "Иное" },
            ifMatch: "\"3\"");
        await Json.ProblemAsync(locked, HttpStatusCode.Conflict, ErrorCodes.StateConflict);
        using var notCancellable = await host.SendAsync(HttpMethod.Post, $"/api/v1/cargo/{id}/cancel", shipper,
            key: "c", ifMatch: "\"3\"");
        await Json.ProblemAsync(notCancellable, HttpStatusCode.Conflict, ErrorCodes.StateConflict);

        var foreign = await Assert.ThrowsAsync<ContractFailure>(() =>
            Port((port, ct) => port.CancelAssignmentAsync(id, 3, Guid.CreateVersion7(), ct)));
        Assert.Equal(ErrorCodes.StateConflict, foreign.Code);
        await Port((port, ct) => port.CancelAssignmentAsync(id, 3, order, ct));
        Assert.Equal("Published", await Database.ScalarAsync<string>("SELECT state FROM cargo.listings WHERE id = $1", id));

        var second = Guid.CreateVersion7();
        await Port((port, ct) => port.AssignAsync(id, 4, second, ct));
        await Port((port, ct) => port.CompleteAsync(id, 5, second, ct));
        Assert.Equal(["cargo.published.v1", "cargo.assigned.v1", "cargo.republished.v1", "cargo.assigned.v1",
            "cargo.completed.v1"], await EventsAsync(id));
        Assert.Equal(second, await Database.ScalarAsync<Guid>("""
            SELECT (body::jsonb -> 'payload' ->> 'orderId')::uuid FROM platform.outbox
            WHERE aggregate_id = $1 AND routing_key = 'cargo.completed.v1'
            """, id));

        Task<bool> Port(Func<ICargoAssignmentPort, CancellationToken, Task> call) => host.InTransactionAsync(
            async (services, ct) =>
            {
                await call(services.GetRequiredService<ICargoAssignmentPort>(), ct);
                return true;
            });
    }

    [PostgresFact]
    public async Task ExpiredPublicationLeavesSearchAndCanBePublishedAgain()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var fresh = await host.PublishAsync(shipper, await host.CreateAsync(shipper));
        var due = await host.PublishAsync(shipper, await host.CreateAsync(shipper));
        await using (var command = Database.DataSource.CreateCommand(
            "UPDATE cargo.listings SET expires_at = clock_timestamp() - interval '1 second' WHERE id = $1"))
        {
            command.Parameters.Add(new() { Value = Json.Id(due) });
            await command.ExecuteNonQueryAsync();
        }

        // Before the sweep, the authoritative read already excludes it by the database clock.
        var driver = host.Actors.Add(BusinessRole.Driver);
        using var staleReviews = await host.SendAsync(HttpMethod.Get,
            $"/api/v1/cargo/{Json.Id(due)}/published-details/reviews", driver);
        Assert.Equal(HttpStatusCode.NotFound, staleReviews.StatusCode);
        using var hidden = await host.SendAsync(HttpMethod.Get, $"/api/v1/cargo/{Json.Id(due)}/published-details",
            host.Actors.Add(BusinessRole.Driver));
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        var ids = ImmutableArray.Create(Json.Id(due), Guid.CreateVersion7(), Json.Id(fresh));
        var published = await host.InTransactionAsync((services, ct) =>
            services.GetRequiredService<ICargoReadService>().GetPublishedAsync(ids, ct));
        Assert.Equal([Json.Id(fresh)], published.Select(snapshot => snapshot.Id));
        var versions = await host.InTransactionAsync((services, ct) =>
            services.GetRequiredService<ICargoReadService>().GetPublishedVersionsAsync(ids, ct));
        var live = Assert.Single(versions);
        Assert.Equal(Json.Id(fresh), live.Key);
        Assert.Equal(Assert.Single(published).Version, live.Value);

        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<CargoExpiry>().SweepAsync(CancellationToken.None));
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<CargoExpiry>().SweepAsync(CancellationToken.None));
        }

        Assert.Equal(new Invalidation(Json.Id(due), 3, CargoReasons.Expired), Assert.Single(host.Invalidations.Calls));
        using var expired = await host.SendAsync(HttpMethod.Get, $"/api/v1/cargo/{Json.Id(due)}", shipper);
        var stored = await Json.ReadAsync(expired, HttpStatusCode.OK);
        Assert.Equal("Expired", Json.Text(stored, "state"));

        using var mine = await host.SendAsync(HttpMethod.Get, "/api/v1/cargo/mine?state=Expired", shipper);
        Assert.Equal(Json.Id(due), Assert.Single((await Json.ReadAsync(mine, HttpStatusCode.OK))
            .GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());

        var again = await host.PublishAsync(shipper, stored, new { expiresAt = Forms.Tomorrow.AddHours(1) });
        Assert.Equal("Published", Json.Text(again, "state"));
        Assert.Equal(["cargo.published.v1", "cargo.expired.v1", "cargo.republished.v1"], await EventsAsync(Json.Id(due)));

        using var late = await host.SendAsync(HttpMethod.Post, $"/api/v1/cargo/{Json.Id(fresh)}/publish", shipper,
            new { expiresAt = Forms.Tomorrow.AddDays(5) }, "late", Json.ETag(fresh));
        await Json.ProblemAsync(late, HttpStatusCode.Conflict, ErrorCodes.StateConflict);
        var draft = await host.CreateAsync(shipper);
        using var beyondPickup = await host.SendAsync(HttpMethod.Post, $"/api/v1/cargo/{Json.Id(draft)}/publish",
            shipper, new { expiresAt = Forms.Tomorrow.AddDays(5) }, "beyond", Json.ETag(draft));
        await Json.ProblemAsync(beyondPickup, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "expiresAt");

        await Assert.ThrowsAsync<ContractFailure>(() => host.InTransactionAsync((services, ct) =>
            services.GetRequiredService<ICargoReadService>().GetPublishedAsync(
                [.. Enumerable.Range(0, 201).Select(_ => Guid.CreateVersion7())], ct)));
    }

    [PostgresFact]
    public async Task OwnerListsArePagedByCursor()
    {
        await using var host = await CargoHost.StartAsync(Database);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var created = new List<Guid>();
        for (int index = 0; index < 5; index++)
        {
            created.Add(Json.Id(await host.CreateAsync(shipper)));
        }

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            using var page = await host.SendAsync(HttpMethod.Get,
                $"/api/v1/cargo/mine?limit=2{(cursor is null ? string.Empty : "&cursor=" + cursor)}", shipper);
            var json = await Json.ReadAsync(page, HttpStatusCode.OK);
            seen.AddRange(json.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            cursor = json.GetProperty("nextCursor").ValueKind == JsonValueKind.Null
                ? null
                : json.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(Enumerable.Reverse(created), seen);
        using var badCursor = await host.SendAsync(HttpMethod.Get, "/api/v1/cargo/mine?cursor=nope", shipper);
        Assert.Equal(HttpStatusCode.BadRequest, badCursor.StatusCode);
        using var tooLarge = await host.SendAsync(HttpMethod.Get, "/api/v1/cargo/mine?limit=101", shipper);
        Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
    }

    private async Task<string[]> EventsAsync(Guid cargoId)
    {
        await using var command = Database.DataSource.CreateCommand(
            "SELECT routing_key FROM platform.outbox WHERE aggregate_id = $1 ORDER BY aggregate_version");
        command.Parameters.Add(new() { Value = cargoId });
        await using var reader = await command.ExecuteReaderAsync();
        var keys = new List<string>();
        while (await reader.ReadAsync())
        {
            keys.Add(reader.GetString(0));
        }

        return [.. keys];
    }
}
