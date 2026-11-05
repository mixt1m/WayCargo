using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WayCargo.BuildingBlocks.Infrastructure;

internal sealed class UtcTimestampConverter : JsonConverter<DateTimeOffset>
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            reader.GetString() is { Length: >= 20 and <= 28 } text &&
            text.EndsWith('Z') &&
            reader.TryGetDateTimeOffset(out DateTimeOffset value))
        {
            return value;
        }

        throw new JsonException("Expected an ISO 8601 UTC timestamp ending in Z.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture));
    }
}
