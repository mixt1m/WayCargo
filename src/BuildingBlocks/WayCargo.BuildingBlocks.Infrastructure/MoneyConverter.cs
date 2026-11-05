using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.BuildingBlocks.Infrastructure;

internal sealed class MoneyConverter : JsonConverter<Money>
{
    public override Money Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        MoneyFields fields = JsonSerializer.Deserialize<MoneyFields>(ref reader, options)
            ?? throw new JsonException("Expected monetary amount and currency.");

        Validate(fields.Amount, fields.Currency);
        return new Money(fields.Amount, fields.Currency);
    }

    public override void Write(Utf8JsonWriter writer, Money value, JsonSerializerOptions options)
    {
        Validate(value.Amount, value.Currency);
        JsonSerializer.Serialize(writer, new MoneyFields(value.Amount, value.Currency), options);
    }

    private static void Validate(decimal amount, string currency)
    {
        if (currency != "RUB" || decimal.Round(amount, 2) != amount ||
            amount <= -10_000_000_000_000_000m || amount >= 10_000_000_000_000_000m)
        {
            throw new JsonException("Expected a RUB amount representable as numeric(18,2).");
        }
    }

    private sealed record MoneyFields(
        [property: JsonConverter(typeof(MoneyAmountConverter))] decimal Amount,
        string Currency);

    private sealed class MoneyAmountConverter : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            decimal value = DecimalStringConverter.ReadValue(ref reader);
            if (reader.GetString() != value.ToString("F2", CultureInfo.InvariantCulture))
            {
                throw new JsonException("Expected a monetary string with exactly two decimal places.");
            }

            return value;
        }

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.ToString("F2", CultureInfo.InvariantCulture));
        }
    }
}
