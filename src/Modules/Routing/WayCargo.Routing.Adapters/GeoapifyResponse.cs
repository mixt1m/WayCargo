using System.Collections.Immutable;
using System.Text.Json;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Routing.Infrastructure;

internal static class GeoapifyResponse
{
    internal static ImmutableArray<GeocodeCandidate> Candidates(JsonElement root, int limit)
    {
        var candidates = ImmutableArray.CreateBuilder<GeocodeCandidate>();
        foreach (var item in root.GetProperty("results").EnumerateArray())
        {
            string? country = String(item, "country_code");
            if (!string.Equals(country, "ru", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var point = new Point(item.GetProperty("lat").GetDouble(), item.GetProperty("lon").GetDouble());
            string label = String(item, "formatted") ?? String(item, "name") ?? throw Invalid();
            double? confidence = item.TryGetProperty("rank", out var rank) &&
                rank.ValueKind != JsonValueKind.Null && rank.TryGetProperty("confidence", out var value) &&
                value.ValueKind != JsonValueKind.Null ? value.GetDouble() : null;
            if (confidence is < 0 or > 1)
            {
                throw Invalid();
            }

            string? timezone = item.TryGetProperty("timezone", out var zone) && zone.ValueKind != JsonValueKind.Null
                ? String(zone, "name") : null;
            var region = new[] { String(item, "state"), String(item, "state_code"), String(item, "county") }
                .Where(part => !string.IsNullOrWhiteSpace(part));
            string regionLabel = string.Join(", ", region);
            candidates.Add(new(point, label, "ru", regionLabel.Length == 0 ? null : regionLabel,
                String(item, "result_type"), confidence, timezone, String(item, "place_id")));
            if (candidates.Count == limit)
            {
                break;
            }
        }

        return candidates.ToImmutable();
    }

    internal static RouteResult Route(JsonElement root, int legCount, string mode, GeoapifyOptions options)
    {
        if (String(root, "type") != "FeatureCollection")
        {
            throw Invalid();
        }

        var features = root.GetProperty("features");
        if (features.GetArrayLength() == 0)
        {
            throw new ContractFailure(ErrorCodes.NoRoute);
        }

        if (features.GetArrayLength() != 1)
        {
            throw Invalid();
        }

        var feature = features[0];
        var properties = feature.GetProperty("properties");
        if (String(properties, "mode") != mode || String(properties, "distance_units") != "meters")
        {
            throw Invalid();
        }

        var geometry = feature.GetProperty("geometry");
        var coordinates = geometry.GetProperty("coordinates");
        var segments = properties.GetProperty("legs");
        if (String(geometry, "type") != "MultiLineString" || coordinates.GetArrayLength() != legCount ||
            segments.GetArrayLength() != legCount)
        {
            throw Invalid();
        }

        int points = 0;
        var lines = ImmutableArray.CreateBuilder<ImmutableArray<Point>>(legCount);
        foreach (var line in coordinates.EnumerateArray())
        {
            int length = line.GetArrayLength();
            points += length;
            if (length < 2 || points > options.MaxGeometryPoints)
            {
                throw Invalid();
            }

            var nodes = ImmutableArray.CreateBuilder<Point>(length);
            foreach (var pair in line.EnumerateArray())
            {
                if (pair.GetArrayLength() != 2)
                {
                    throw Invalid();
                }

                nodes.Add(new(pair[1].GetDouble(), pair[0].GetDouble()));
            }

            lines.Add(nodes.MoveToImmutable());
        }

        var legs = segments.EnumerateArray().Select(Measure).ToImmutableArray();
        var territory = ReadTerritory(properties, segments);
        bool? ferry = Flag(properties, "ferry");
        var warnings = ImmutableArray.CreateBuilder<string>();
        warnings.Add("TruckLengthAndWidthNotVerified");
        if (territory == Territory.Unknown)
        {
            warnings.Add("DomesticRouteUnconfirmed");
        }

        if (territory == Territory.ForeignDetected)
        {
            warnings.Add("ForeignTransit");
        }

        if (ferry == true)
        {
            warnings.Add("Ferry");
        }

        // Include the applied preset in the provider revision captured with the route.
        return new(lines.MoveToImmutable(), legs, Measure(properties), territory, ferry, Flag(properties, "toll"),
            null, $"geoapify/{options.ProviderRevision}/{mode}", String(properties, "dataset"), warnings.ToImmutable());
    }

    internal static ImmutableArray<Cell> Matrix(JsonElement root, int rows, int columns)
    {
        var cells = new Cell?[rows * columns];
        foreach (var row in root.GetProperty("sources_to_targets").EnumerateArray())
        {
            foreach (var item in row.EnumerateArray())
            {
                int source = item.GetProperty("source_index").GetInt32();
                int target = item.GetProperty("target_index").GetInt32();
                if (source < 0 || source >= rows || target < 0 || target >= columns)
                {
                    throw Invalid();
                }

                int index = source * columns + target;
                if (cells[index] is not null)
                {
                    throw Invalid();
                }

                long? distance = Metric(item, "distance");
                long? time = Metric(item, "time");
                cells[index] = new(source, target, distance.HasValue && time.HasValue
                    ? new(distance.Value, time.Value) : null);
            }
        }

        return cells.Select((cell, index) => cell ?? new(index / columns, index % columns, null)).ToImmutableArray();
    }

    private static Territory ReadTerritory(JsonElement route, JsonElement legs)
    {
        var countries = Countries(route);
        var legCountries = legs.EnumerateArray().Select(Countries).ToArray();
        var areas = route.TryGetProperty("admin_areas", out var adminAreas) &&
            adminAreas.ValueKind != JsonValueKind.Null
            ? adminAreas.EnumerateArray().Select(area => String(area, "country_code")) : [];
        if (countries.Concat(legCountries.SelectMany(codes => codes)).Concat(areas)
            .Any(c => c is not null && c.Length == 2 && !IsRussian(c)))
        {
            return Territory.ForeignDetected;
        }

        return AreRussian(countries) || legCountries.All(AreRussian)
            ? Territory.DomesticConfirmed : Territory.Unknown;
    }

    private static string?[] Countries(JsonElement item) =>
        item.TryGetProperty("country_code", out var codes) && codes.ValueKind != JsonValueKind.Null
            ? codes.EnumerateArray().Select(code => code.GetString()).ToArray() : [];

    private static bool IsRussian(string? code) => string.Equals(code, "ru", StringComparison.OrdinalIgnoreCase);

    private static bool AreRussian(string?[] codes) => codes.Length > 0 && codes.All(IsRussian);

    private static Leg Measure(JsonElement item) =>
        new(Metric(item, "distance") ?? throw Invalid(), Metric(item, "time") ?? throw Invalid());

    private static long? Metric(JsonElement item, string name)
    {
        var value = item.GetProperty(name);
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        decimal number = value.GetDecimal();
        // Keep values and later credit arithmetic bounded even for malformed provider data.
        if (number is < 0 or > int.MaxValue)
        {
            throw Invalid();
        }

        return (long)Math.Round(number, MidpointRounding.AwayFromZero);
    }

    internal static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static bool? Flag(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetBoolean() : null;

    private static ContractFailure Invalid() => new(ErrorCodes.InvalidProviderResponse);
}
