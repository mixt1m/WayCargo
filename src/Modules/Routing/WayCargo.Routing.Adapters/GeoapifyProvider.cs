using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Routing.Infrastructure;

internal sealed class GeoapifyProvider(GeoapifyTransport transport, IOptions<GeoapifyOptions> configuration)
    : IGeocoder, IAddressAutocompleteProvider, IRoutingProvider
{
    private readonly GeoapifyOptions options = configuration.Value;

    public Task<ImmutableArray<GeocodeCandidate>> SuggestAsync(string text, int limit, CancellationToken ct) =>
        GeocodeAsync("autocomplete", text, limit, ct);

    public Task<ImmutableArray<GeocodeCandidate>> SearchAsync(string text, int limit, CancellationToken ct) =>
        GeocodeAsync("search", text, limit, ct);

    public Task<GeocodeCandidate?> ReverseAsync(Point point, CancellationToken ct)
    {
        if (point is null)
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        string path = QueryHelpers.AddQueryString("v1/geocode/reverse", new Dictionary<string, string?>
        {
            ["lat"] = Number(point.Latitude), ["lon"] = Number(point.Longitude),
            ["format"] = "json", ["lang"] = "ru", ["limit"] = "1"
        });
        return transport.QueryAsync(path, null, 1, "", root => GeoapifyResponse.Candidates(root, 1).FirstOrDefault(),
            static _ => 0, ct);
    }

    private Task<ImmutableArray<GeocodeCandidate>> GeocodeAsync(string endpoint, string text, int limit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (text is null || text.Length > 300 || limit is < 1 or > 5)
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        text = text.Trim();
        if (text.Length < 2)
        {
            return Task.FromResult(ImmutableArray<GeocodeCandidate>.Empty);
        }

        string path = QueryHelpers.AddQueryString($"v1/geocode/{endpoint}", new Dictionary<string, string?>
        {
            ["text"] = text, ["format"] = "json", ["lang"] = "ru",
            ["filter"] = "countrycode:ru", ["limit"] = limit.ToString(CultureInfo.InvariantCulture)
        });
        return transport.QueryAsync(path, null, 1, "", root => GeoapifyResponse.Candidates(root, limit),
            static _ => 0, ct);
    }

    public Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct)
    {
        if (request is null || !ValidPoints(request.Stops, 2, options.MaxStops))
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        string mode = SelectMode(request.Profile);
        string waypoints = string.Join('|', request.Stops.Select(p => $"{Number(p.Latitude)},{Number(p.Longitude)}"));
        string path = QueryHelpers.AddQueryString("v1/routing", new Dictionary<string, string?>
        {
            ["waypoints"] = waypoints, ["mode"] = mode, ["intermediate_waypoint_mode"] = "stopover",
            ["optimize_stops"] = "false", ["units"] = "metric", ["lang"] = "ru",
            ["format"] = "geojson", ["details"] = "admin_areas", ["traffic"] = "free_flow"
        });
        return transport.QueryAsync(path, null, request.Stops.Length - 1, ProfileKey(request.Profile),
            root => GeoapifyResponse.Route(root, request.Stops.Length - 1, mode, options),
            static route => DistanceCredits(route.Total.DistanceMeters), ct);
    }

    public Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest request, CancellationToken ct)
    {
        if (request is null || !ValidPoints(request.Sources, 1, options.MaxMatrixCells) ||
            !ValidPoints(request.Targets, 1, options.MaxMatrixCells) ||
            request.Sources.Length * request.Targets.Length > options.MaxMatrixCells)
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        string mode = SelectMode(request.Profile);
        var body = JsonSerializer.Serialize(new
        {
            mode, units = "metric", traffic = "free_flow",
            sources = request.Sources.Select(p => new { location = new[] { Coordinate(p.Longitude), Coordinate(p.Latitude) } }),
            targets = request.Targets.Select(p => new { location = new[] { Coordinate(p.Longitude), Coordinate(p.Latitude) } })
        });
        int rows = request.Sources.Length;
        int columns = request.Targets.Length;
        int credits = Math.Max(rows, columns) * Math.Min(Math.Min(rows, columns), 10);
        return transport.QueryAsync("v1/routematrix", body, credits, ProfileKey(request.Profile),
            root => GeoapifyResponse.Matrix(root, rows, columns),
            static cells => cells.Sum(c => DistanceCredits(c.Estimate?.DistanceMeters ?? 0)), ct);
    }

    private static int DistanceCredits(long meters) => (int)(meters / 500_000);

    private string SelectMode(TruckProfile profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.Revision) || profile.Revision.Length > 128 ||
            profile.GrossKg is <= 0 || profile.Exterior is { LengthMm: <= 0 } or { WidthMm: <= 0 } or { HeightMm: <= 0 })
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        if (profile.Exterior is not { HeightMm: <= 4100 } || profile.GrossKg is not (<= 40_000))
        {
            throw new ContractFailure(ErrorCodes.UnsupportedProfile);
        }

        if (profile.GrossKg <= 22_000)
        {
            return "truck";
        }

        return options.EnableHeavyTruck ? "heavy_truck" : throw new ContractFailure(ErrorCodes.UnsupportedProfile);
    }

    private static bool ValidPoints(ImmutableArray<Point> points, int min, int max) =>
        !points.IsDefault && points.Length >= min && points.Length <= max && points.All(p => p is not null);

    private static string ProfileKey(TruckProfile profile) => JsonSerializer.Serialize(new
    {
        profile.Revision, profile.Exterior, GrossKg = profile.GrossKg?.ToString("G29", CultureInfo.InvariantCulture)
    });

    private static double Coordinate(double number) => number == 0 ? 0 : number;

    private static string Number(double number) => Coordinate(number).ToString("R", CultureInfo.InvariantCulture);
}
