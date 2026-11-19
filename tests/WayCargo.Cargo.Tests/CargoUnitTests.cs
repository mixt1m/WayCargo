using System.Collections.Immutable;
using System.Text.Json;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;
using WayCargo.Cargo.Presentation;

namespace WayCargo.Cargo.Tests;

public sealed class CargoUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1200, 800, 900, 1, "0.864")]
    [InlineData(1200, 800, 900, 4, "3.456")]
    [InlineData(1, 1, 1, 1, "0.000000001")]
    [InlineData(30_000, 30_000, 30_000, 500, "13500000")]
    public void BoxVolumeIsExact(int length, int width, int height, int quantity, string expected)
    {
        var group = Group(quantity, new SizeMm(length, width, height));
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            CargoListing.TotalVolumeM3([group]));
        Assert.Equal(expected, JsonSerializer.Serialize(CargoListing.TotalVolumeM3([group]), WireJson.Options).Trim('"'));
    }

    [Fact]
    public void OtherShapesUseTheDeclaredVolume()
    {
        var roll = Group(3, null) with { Shape = "Cylinder", DeclaredVolumeM3 = 0.25m };
        Assert.Equal(0.75m + 0.864m, CargoListing.TotalVolumeM3([roll, Group(1, new SizeMm(1200, 800, 900))]));
        Assert.Empty(CargoValidation.Validate(Terms([roll])));
        Assert.Contains("groups[0].declaredVolumeM3",
            CargoValidation.Validate(Terms([roll with { DeclaredVolumeM3 = null }])).Keys);
        Assert.Contains("groups[0].declaredVolumeM3",
            CargoValidation.Validate(Terms([Group(1, new SizeMm(1, 1, 1)) with { DeclaredVolumeM3 = 1m }])).Keys);
    }

    [Fact]
    public void ValidationNamesTheFieldsOfTheForm()
    {
        var terms = Terms([Group(1, new SizeMm(0, 800, 900)) with
        {
            MassKg = 1.0001m,
            MaxTopMassKg = 10m,
            Stackable = false,
            AllowedOrientations = [Orientation.XYZ, Orientation.XYZ],
            RequiredTemperature = new(5m, 2m)
        }]) with
        {
            Title = " ",
            Price = new(10.001m, "RUB")
        };
        terms = terms with
        {
            Pickup = terms.Pickup with { Place = terms.Pickup.Place with { TimeZoneId = "Moscow" } },
            Delivery = terms.Delivery with { Window = new(Now.AddDays(-2), Now.AddDays(-1)) }
        };

        var errors = CargoValidation.Validate(terms);
        Assert.Equal(new[]
        {
            "delivery.window", "groups[0].allowedOrientations", "groups[0].massKg", "groups[0].maxTopMassKg",
            "groups[0].requiredTemperature", "groups[0].size", "pickup.place.timeZoneId", "price", "title"
        }, errors.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void LimitsAreCheckedOnDeclaredCounts()
    {
        var huge = Group(500, new SizeMm(1000, 1000, 1000)) with { MassKg = 100_000m };
        var errors = CargoValidation.Validate(Terms([huge, Group(1, new SizeMm(1, 1, 1))]));
        Assert.Equal(2, errors["groups"].Length);
    }

    [Fact]
    public void EditedGroupsKeepTheirPlaceIds()
    {
        var first = CargoListing.AssignIds([Group(3, new SizeMm(1, 1, 1))], [])!.Value;
        var ids = first[0].PieceIds;
        Assert.Equal(3, ids.Distinct().Count());

        var fewer = CargoListing.AssignIds([first[0] with { Quantity = 2 }, Group(1, null)], first)!.Value;
        Assert.Equal(ids[..2].ToArray(), fewer[0].PieceIds.ToArray());
        Assert.NotEqual(Guid.Empty, fewer[1].Id);
        Assert.Single(fewer[1].PieceIds);
        Assert.Null(CargoListing.AssignIds([Group(1, null) with { Id = Guid.CreateVersion7() }], first));
    }

    [Fact]
    public void LifecycleVersionsEveryTransition()
    {
        var groups = CargoListing.AssignIds([Group(2, new SizeMm(100, 100, 100))], [])!.Value;
        var listing = CargoListing.Create(Guid.CreateVersion7(), Terms(groups), Now);
        Assert.Null(listing.ToSnapshot());
        Assert.Equal(CargoRefusals.InvalidInput, listing.Publish(Now.AddDays(31), Now));
        Assert.Null(listing.Publish(Now.AddHours(20), Now));
        Assert.Equal(2, listing.Version);
        var snapshot = listing.ToSnapshot()!;
        Assert.Equal(2, snapshot.Pieces.Length);
        Assert.Equal(0.002m, snapshot.TotalVolumeM3);

        // Narrowing the pickup window pulls the end of the publication in with it.
        var narrowed = listing.Current.Terms with
        {
            Pickup = listing.Current.Terms.Pickup with { Window = new(Now.AddHours(10), Now.AddHours(12)) }
        };
        Assert.Null(listing.Revise(narrowed, out bool changed));
        Assert.True(changed);
        Assert.Equal(Now.AddHours(12), listing.Current.ExpiresAt);

        var order = Guid.CreateVersion7();
        Assert.Equal(CargoRefusals.StaleVersion, listing.Assign(2, order, Now));
        Assert.Equal(CargoRefusals.Expired, listing.Assign(3, order, Now.AddHours(13)));
        Assert.Null(listing.Assign(3, order, Now));
        Assert.Equal(CargoRefusals.StateConflict, listing.Revise(narrowed with { Title = "x" }, out _));
        Assert.Equal(CargoRefusals.StateConflict, listing.Cancel());
        Assert.Null(listing.CancelAssignment(4, order, Now.AddHours(13)));
        Assert.Equal(CargoState.Expired, listing.State);
        Assert.Null(listing.AssignedOrderId());
        Assert.Equal(CargoRefusals.StateConflict, listing.Cancel());
        Assert.Equal(CargoRefusals.StateConflict, listing.Expire(Now.AddDays(1)));
    }

    [Fact]
    public void CarrierCardRoundsTheLocation()
    {
        var state = CargoListing.Create(Guid.CreateVersion7(), Terms([Group(1, new SizeMm(1, 1, 1))]), Now).Current with
        {
            State = CargoState.Published,
            ExpiresAt = Now.AddHours(1),
            PublishedAt = Now
        };
        var card = CargoViews.Card(state);
        Assert.Equal(new Point(55.8, 37.6), card.Pickup.ApproximateLocation);
        string json = JsonSerializer.Serialize(card, WireJson.Options);
        Assert.DoesNotContain("Тверская", json, StringComparison.Ordinal);
    }

    [Fact]
    public void PatchAcceptsOnlyFormMembers()
    {
        var terms = Terms([Group(1, new SizeMm(1, 1, 1))]);
        var patch = CargoEndpoints.ParsePatch(JsonDocument.Parse("""
            {"description":null,"price":{"amount":"20000.00","currency":"RUB"}}
            """).RootElement);
        var patched = patch!(terms);
        Assert.Null(patched.Description);
        Assert.Equal(20000m, patched.Price.Amount);
        Assert.Equal(terms.Groups, patched.Groups);
        Assert.Null(CargoEndpoints.ParsePatch(JsonDocument.Parse("""{"version":"2"}""").RootElement));
        Assert.Null(CargoEndpoints.ParsePatch(JsonDocument.Parse("""{"title":null}""").RootElement));
        Assert.Null(CargoEndpoints.ParsePatch(JsonDocument.Parse("""{"price":{"amount":1}}""").RootElement));
        Assert.Null(CargoEndpoints.ParsePatch(JsonDocument.Parse("{}").RootElement));
    }

    [Fact]
    public void CursorsRoundTrip()
    {
        var id = Guid.CreateVersion7();
        Assert.True(CargoEndpoints.TryReadCursor(CargoEndpoints.Cursor(id), out var parsed));
        Assert.Equal(id, parsed);
        Assert.False(CargoEndpoints.TryReadCursor("AAAAAAAAAAAAAAAAAAAAA!", out _));
    }

    private static CargoGroup Group(int quantity, SizeMm? size) => new(Guid.Empty, quantity,
        size is null ? "Bag" : CargoGroup.Cuboid, size, 10m, size is null ? 0.1m : null, [Orientation.XYZ], true, null,
        true, null, [], [], true, []);

    private static CargoTerms Terms(ImmutableArray<CargoGroup> groups) => new("Груз", null,
        new(new(new(55.7558, 37.6176), "Москва, Тверская, 1", "Europe/Moscow"), "Москва",
            new(Now.AddHours(10), Now.AddHours(20)), 0),
        new(new(new(59.9343, 30.3351), "Санкт-Петербург, Невский, 1", "Europe/Moscow"), "Санкт-Петербург",
            new(Now.AddDays(1), Now.AddDays(1).AddHours(8)), 0),
        groups, new(1000m, "RUB"));
}

internal static class ListingExtensions
{
    public static Guid? AssignedOrderId(this CargoListing listing) => listing.Current.AssignedOrderId;
}
