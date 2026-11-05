using System.Text.Json;
using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.BuildingBlocks.Infrastructure;

internal sealed class PointConverter : JsonConverter<Point>
{
    public override Point Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        Coordinates coordinates = JsonSerializer.Deserialize<Coordinates>(ref reader, options)
            ?? throw new JsonException("Expected a WGS84 point.");

        try
        {
            return new Point(coordinates.Latitude, coordinates.Longitude);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new JsonException("Expected a point within WGS84 bounds.", exception);
        }
    }

    public override void Write(Utf8JsonWriter writer, Point value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("latitude", value.Latitude);
        writer.WriteNumber("longitude", value.Longitude);
        writer.WriteEndObject();
    }

    private sealed record Coordinates(double Latitude, double Longitude);
}
