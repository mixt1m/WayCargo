using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WayCargo.BuildingBlocks.Infrastructure;

internal sealed class Int64StringConverter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            long.TryParse(reader.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value))
        {
            return value;
        }

        throw new JsonException("Expected an Int64 string.");
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }
}

internal sealed class DecimalStringConverter : JsonConverter<decimal>
{
    private const string Format = "0.############################";
    private const NumberStyles Styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return ReadValue(ref reader);
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString(Format, CultureInfo.InvariantCulture));
    }

    internal static decimal ReadValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } text ||
            !decimal.TryParse(text, Styles, CultureInfo.InvariantCulture, out decimal value))
        {
            throw new JsonException("Expected a decimal string.");
        }

        // TryParse can round values with more digits than decimal can represent.
        string normalized = text.Contains('.') ? text.TrimEnd('0').TrimEnd('.') : text;
        if (normalized != value.ToString(Format, CultureInfo.InvariantCulture))
        {
            throw new JsonException("Expected an exactly representable decimal string.");
        }

        return value;
    }
}
