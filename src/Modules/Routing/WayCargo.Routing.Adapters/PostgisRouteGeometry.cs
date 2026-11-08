using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

using Npgsql;
using NpgsqlTypes;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Routing.Contracts.V1;

using Point = WayCargo.BuildingBlocks.Domain.Point;

namespace WayCargo.Routing.Infrastructure;

public sealed class PostgisRouteGeometry(NpgsqlDataSource dataSource)
{
    private const int Wgs84 = 4326;
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), Wgs84);

    public static MultiLineString ToMultiLineString(RouteResult route)
    {
        if (route is null || route.Lines.IsDefaultOrEmpty || route.Lines.Length > 49 ||
            route.Lines.Any(line => line.IsDefault || line.Length < 2) ||
            route.Lines.Sum(line => (long)line.Length) > 250_000 ||
            route.Lines.Any(line => line.Any(p => p is null)))
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        return Factory.CreateMultiLineString(route.Lines.Select(line =>
            Factory.CreateLineString(line.Select(p => new Coordinate(p.Longitude, p.Latitude)).ToArray())).ToArray());
    }

    public async Task<bool> IsWithinCorridorAsync(RouteResult route, Point point, double radiusMeters,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (point is null || !double.IsFinite(radiusMeters) || radiusMeters < 0)
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        await using var command = dataSource.CreateCommand("""
            SELECT ST_DWithin(
                ST_GeomFromWKB($1, 4326)::geography,
                ST_SetSRID(ST_MakePoint($2, $3), 4326)::geography,
                $4)
            """);
        command.Parameters.Add(new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea,
            TypedValue = new WKBWriter().Write(ToMultiLineString(route)) });
        command.Parameters.Add(new NpgsqlParameter<double> { TypedValue = point.Longitude });
        command.Parameters.Add(new NpgsqlParameter<double> { TypedValue = point.Latitude });
        command.Parameters.Add(new NpgsqlParameter<double> { TypedValue = radiusMeters });
        return await command.ExecuteScalarAsync(ct) is true;
    }
}
