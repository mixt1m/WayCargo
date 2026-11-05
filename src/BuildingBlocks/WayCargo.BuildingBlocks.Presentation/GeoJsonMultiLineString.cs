using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.BuildingBlocks.Presentation;

public sealed record GeoJsonMultiLineString(ImmutableArray<ImmutableArray<ImmutableArray<double>>> Coordinates)
{
    public string Type => "MultiLineString";

    public static GeoJsonMultiLineString FromLines(ImmutableArray<ImmutableArray<Point>> lines)
    {
        return new(lines.Select(static line =>
            line.Select(static point => ImmutableArray.Create(point.Longitude, point.Latitude)).ToImmutableArray())
            .ToImmutableArray());
    }
}
