using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WayCargo.BuildingBlocks.Infrastructure;

public static class WireJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    public static void Configure(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.PropertyNameCaseInsensitive = false;
        options.NumberHandling = JsonNumberHandling.Strict;
        options.RespectNullableAnnotations = true;
        options.RespectRequiredConstructorParameters = true;
        options.Converters.Add(new Int64StringConverter());
        options.Converters.Add(new DecimalStringConverter());
        options.Converters.Add(new MoneyConverter());
        options.Converters.Add(new PointConverter());
        options.Converters.Add(new UtcTimestampConverter());
        options.Converters.Add(new ImmutableArrayConverterFactory());
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
    }

    // Hash inputs use fixed v1 DTOs. Callers must supply sets sorted by ordinal.
    public static byte[] SerializeCanonical<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static string Sha256<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(SerializeCanonical(value)));

    private static JsonSerializerOptions CreateOptions()
    {
        JsonSerializerOptions options = new();
        Configure(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
