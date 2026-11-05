using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Foundation.Tests;

public sealed class JsonContractTests
{
    [Fact]
    public void WireFormatsPreservePrecisionAndIgnoreTheCurrentCulture()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            WireExample example = new(0.001m, 0.000000001m, 9007199254740993, new Money(18000m, "RUB"),
                new Point(55.5, 37.5), 1, Territory.Unknown,
                new DateTimeOffset(2026, 12, 8, 13, 30, 0, TimeSpan.FromHours(3)).AddTicks(1234567));

            const string expected = """
                {"massKg":"0.001","volumeM3":"0.000000001","distanceMeters":"9007199254740993","price":{"amount":"18000.00","currency":"RUB"},"location":{"latitude":55.5,"longitude":37.5},"count":1,"territory":"Unknown","occurredAt":"2026-12-08T10:30:00.1234567Z"}
                """;
            Assert.Equal(expected, JsonSerializer.Serialize(example, WireJson.Options));

            WireExample actual = JsonSerializer.Deserialize<WireExample>(expected, WireJson.Options)!;
            Assert.Equal(example, actual);
            Assert.Equal(TimeSpan.Zero, actual.OccurredAt.Offset);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData("\"9223372036854775808\"", false)]
    [InlineData("\"1e3\"", false)]
    [InlineData("\"1,000\"", false)]
    [InlineData("\"9223372036854775807\"", true)]
    [InlineData("\"-9223372036854775808\"", true)]
    public void Int64RequiresAnInRangeDecimalString(string json, bool valid)
    {
        if (valid)
        {
            Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<long>(json, WireJson.Options), WireJson.Options));
        }
        else
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<long>(json, WireJson.Options));
        }
    }

    [Theory]
    [InlineData("0.001")]
    [InlineData("\"1e-9\"")]
    [InlineData("\"0,001\"")]
    [InlineData("\"0.00000000000000000000000000001\"")]
    [InlineData("\"79228162514264337593543950336\"")]
    [InlineData("\"7922816251426433759354395033.56\"")]
    public void DecimalRejectsInvalidOrLossyInput(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>(json, WireJson.Options));
    }

    [Theory]
    [InlineData("1.2345678901234567890123456789")]
    [InlineData("0.0000000000000000000000000001")]
    [InlineData("79228162514264337593543950335")]
    [InlineData("-79228162514264337593543950335")]
    public void DecimalSupportsTheFullClrRange(string invariant)
    {
        string json = $"\"{invariant}\"";
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<decimal>(json, WireJson.Options), WireJson.Options));
    }

    [Theory]
    [InlineData("""{"amount":"1","currency":"RUB"}""")]
    [InlineData("""{"amount":"1.001","currency":"RUB"}""")]
    [InlineData("""{"amount":"10000000000000000.00","currency":"RUB"}""")]
    [InlineData("""{"amount":"1.00","currency":"USD"}""")]
    [InlineData("""{"amount":"1.00"}""")]
    public void MoneyRequiresRubAndTwoDecimalPlaces(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Money>(json, WireJson.Options));
    }

    [Fact]
    public void ArraysDistinguishEmptyFromMissingAndRejectNullElements()
    {
        Assert.Equal("[]", JsonSerializer.Serialize(ImmutableArray<string>.Empty, WireJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(ImmutableArray<string>), WireJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ImmutableArray<string>>("[null]", WireJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Verification>("""{"passed":true}""", WireJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Verification>("""{"passed":true,"violations":null}""", WireJson.Options));
    }

    [Fact]
    public void RoutingDtoKeepsMatrixDirectionAndMissingEstimates()
    {
        ImmutableArray<Cell> matrix = [new(0, 1, new Leg(100, 8)), new(1, 0, new Leg(200, 16)), new(1, 1, null)];
        string json = JsonSerializer.Serialize(matrix, WireJson.Options);
        Assert.Equal("""[{"sourceIndex":0,"targetIndex":1,"estimate":{"distanceMeters":"100","drivingSeconds":"8"}},{"sourceIndex":1,"targetIndex":0,"estimate":{"distanceMeters":"200","drivingSeconds":"16"}},{"sourceIndex":1,"targetIndex":1,"estimate":null}]""", json);
        Assert.Equal(matrix.ToArray(), JsonSerializer.Deserialize<ImmutableArray<Cell>>(json, WireJson.Options).ToArray());
    }

    [Fact]
    public void GeoJsonUsesLongitudeFirstAndPreservesLineOrder()
    {
        GeoJsonMultiLineString geometry = GeoJsonMultiLineString.FromLines(
            [[new Point(55, 37), new Point(56, 38)], [new Point(57, 39), new Point(58, 40)]]);
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(geometry, WireJson.Options));
        Assert.Equal("MultiLineString", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("[[[37,55],[38,56]],[[39,57],[40,58]]]", json.RootElement.GetProperty("coordinates").GetRawText());
    }

    [Fact]
    public void InvalidCoordinatesEnumsAndUtcFormatsFailAtTheWire()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Point>("""{"latitude":91,"longitude":0}""", WireJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Territory>("0", WireJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Territory>("\"0\"", WireJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DateTimeOffset>("\"2026-12-08T10:30:00+00:00\"", WireJson.Options));
    }

    private sealed record WireExample(decimal MassKg, decimal VolumeM3, long DistanceMeters, Money Price,
        Point Location, int Count, Territory Territory, DateTimeOffset OccurredAt);
}
