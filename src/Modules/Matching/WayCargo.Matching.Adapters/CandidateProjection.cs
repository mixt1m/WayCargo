using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

public sealed record CandidateKey(Guid Id, DateTimeOffset WindowEnd, long Version = 0);

public sealed class CandidateProjection(NpgsqlDataSource db, ICargoReadService cargo, IRoutingProvider routing)
{
    private (Guid Trip, long TripVersion, long VehicleVersion, RouteResult Route)? activeCorridor;

    public async Task ApplyAsync(IntegrationEvent<CargoChanged> message, NpgsqlTransaction inboxTransaction, CancellationToken ct)
    {
        if (message.AggregateId != message.Payload.CargoId || message.SchemaVersion != 1 || message.AggregateVersion < 1)
            throw new ContractFailure(ErrorCodes.InvalidInput);
        var snapshot = message.Payload.State == CargoState.Published
            ? await cargo.GetAsync(message.AggregateId, ReadMode.Snapshot, ct) : null;
        if (message.Payload.State == CargoState.Published && (snapshot is null || snapshot.Version < message.AggregateVersion))
            throw new ContractFailure(ErrorCodes.ProviderUnavailable);
        bool published = snapshot?.State == CargoState.Published;
        await using var command = new NpgsqlCommand("""
            INSERT INTO matching.cargo_candidates AS c
              (cargo_id,version,published,expires_at,pickup,dropoff,mass_kg,volume_m3,pickup_end,delivery_start,
               short_side,middle_side,long_side,min_temp,max_temp)
            VALUES (@id,@version,@published,@expires,
              ST_SetSRID(ST_MakePoint(@px::float8,@py::float8),4326)::geography,
              ST_SetSRID(ST_MakePoint(@dx::float8,@dy::float8),4326)::geography,
              @mass,@volume,@pickup,@delivery,@short,@middle,@long,@min,@max)
            ON CONFLICT(cargo_id) DO UPDATE SET version=excluded.version,published=excluded.published,
              expires_at=excluded.expires_at,pickup=excluded.pickup,dropoff=excluded.dropoff,mass_kg=excluded.mass_kg,
              volume_m3=excluded.volume_m3,pickup_end=excluded.pickup_end,delivery_start=excluded.delivery_start,
              short_side=excluded.short_side,middle_side=excluded.middle_side,long_side=excluded.long_side,
              min_temp=excluded.min_temp,max_temp=excluded.max_temp
            WHERE excluded.version > c.version
            """, inboxTransaction.Connection ?? throw new InvalidOperationException("The Inbox transaction must be open."),
            inboxTransaction);
        var sides = snapshot?.Pieces.Where(p => p.Size is not null).Select(p =>
            new[] { p.Size!.LengthMm, p.Size.WidthMm, p.Size.HeightMm }.Order().ToArray()).ToArray() ?? [];
        Sql.Bind(command, ("short", sides.Select(s => (int?)s[0]).Max()), ("middle", sides.Select(s => (int?)s[1]).Max()),
            ("long", sides.Select(s => (int?)s[2]).Max()), ("min", snapshot?.Pieces.Max(p => p.RequiredTemperature?.MinCelsius)),
            ("max", snapshot?.Pieces.Min(p => p.RequiredTemperature?.MaxCelsius)));
        Sql.Bind(command, ("id", message.AggregateId), ("version", snapshot?.Version ?? message.AggregateVersion),
            ("published", published), ("expires", snapshot?.ExpiresAt), ("px", snapshot?.Pickup.Place.Location.Longitude),
            ("py", snapshot?.Pickup.Place.Location.Latitude), ("dx", snapshot?.Delivery.Place.Location.Longitude),
            ("dy", snapshot?.Delivery.Place.Location.Latitude), ("mass", snapshot?.TotalMassKg),
            ("volume", snapshot?.TotalVolumeM3), ("pickup", snapshot?.Pickup.Window.End), ("delivery", snapshot?.Delivery.Window.Start));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<CandidateKey>> PageAsync(TripSnapshot trip, VehicleSpecSnapshot vehicle,
        CandidateKey? cursor, int count, CancellationToken ct)
    {
        var completed = trip.CurrentRoute.Stops.TakeWhile(s => s.Stop.State == StopState.Completed).Count();
        var lines = trip.CurrentRoute.Route.Lines.Skip(Math.Max(0, completed - 1)).ToArray();
        if (lines.Length == 0) return [];
        if (trip.State == TripState.Active && (completed > 0 ||
            trip.OriginForCalculation != trip.CurrentRoute.Stops[0].Stop.Visit.Place.Location))
        {
            var remaining = trip.CurrentRoute.Stops.Skip(completed).Select(s => s.Stop.Visit.Place.Location).ToArray();
            if (remaining.Length == 0) return [];
            if (remaining.Length + 1 > 50) throw new ContractFailure(ErrorCodes.NotFoundWithinBudget);
            // Routing owns caching, provider quotas and request limits. A chord cannot represent a road detour.
            if (activeCorridor is not { } cached || cached.Trip != trip.Id ||
                cached.TripVersion != trip.Version || cached.VehicleVersion != vehicle.Version)
            {
                RouteRequest request = new([trip.OriginForCalculation, .. remaining],
                    new(vehicle.Exterior, vehicle.MaxGrossKg, vehicle.Version.ToString(CultureInfo.InvariantCulture)));
                var route = trip.PrimaryOrderId.HasValue || trip.CurrentRoute.Route.Legs[^1] == new Leg(0, 0)
                    ? await routing.RouteLogicalStopsAsync(request, ct)
                    : await routing.RouteAsync(request, ct);
                activeCorridor = (trip.Id, trip.Version, vehicle.Version, route);
            }
            lines = activeCorridor.Value.Route.Lines.ToArray();
        }
        var coordinates = lines.Select(line => line.Select(p => new[] { p.Longitude, p.Latitude }).ToArray()).ToArray();
        var geojson = JsonSerializer.Serialize(new { type = "MultiLineString", coordinates });
        // A dense corridor can fill the page from the ordered index. For a sparse corridor,
        // bound the ordered probe and let GiST find the remaining rows in the same snapshot.
        var after = cursor is null ? "" : "AND (pickup_end,cargo_id) > (@window,@id)";
        await using var cmd = db.CreateCommand($"""
            WITH remaining AS NOT MATERIALIZED (
                SELECT cargo_id,pickup_end,version,pickup,dropoff,
                       (expires_at > statement_timestamp() AND mass_kg <= @kg AND volume_m3 <= @volume
                         AND delivery_start <= @end
                         AND (short_side IS NULL OR short_side <= @short)
                         AND (middle_side IS NULL OR middle_side <= @middle)
                         AND (long_side IS NULL OR long_side <= @long)
                         AND (min_temp IS NULL OR @max::numeric IS NULL OR min_temp <= @max)
                         AND (max_temp IS NULL OR @min::numeric IS NULL OR max_temp >= @min)) AS eligible
                FROM matching.cargo_candidates
                WHERE published AND pickup_end >= @start
                  {after}
            ), head AS MATERIALIZED (
                SELECT * FROM remaining ORDER BY pickup_end,cargo_id LIMIT @probe
            ), head_matches AS MATERIALIZED (
                SELECT cargo_id,pickup_end,version FROM head
                WHERE eligible AND ST_DWithin(pickup,ST_GeomFromGeoJSON(@line)::geography,@radius)
                  AND ST_DWithin(dropoff,ST_GeomFromGeoJSON(@line)::geography,@radius)
                ORDER BY pickup_end,cargo_id LIMIT @count
            )
            SELECT * FROM head_matches
            UNION ALL
            (SELECT cargo_id,pickup_end,version FROM remaining
             WHERE eligible AND (SELECT count(*) FROM head_matches) < @count
               AND (SELECT count(*) FROM head) = @probe
               AND (pickup_end,cargo_id) >
                   (SELECT pickup_end,cargo_id FROM head ORDER BY pickup_end DESC,cargo_id DESC LIMIT 1)
               AND ST_DWithin(pickup,ST_GeomFromGeoJSON(@line)::geography,@radius)
               AND ST_DWithin(dropoff,ST_GeomFromGeoJSON(@line)::geography,@radius)
             ORDER BY pickup_end,cargo_id LIMIT @count)
            ORDER BY pickup_end,cargo_id LIMIT @count
            """);
        var size = vehicle.Interior;
        var sides = size is null ? [int.MaxValue, int.MaxValue, int.MaxValue] :
            new[] { size.LengthMm, size.WidthMm, size.HeightMm }.Order().ToArray();
        Sql.Bind(cmd, ("short", sides[0]), ("middle", sides[1]), ("long", sides[2]),
            ("min", vehicle.OperatingRange?.MinCelsius), ("max", vehicle.OperatingRange?.MaxCelsius));
        Sql.Bind(cmd, ("kg", vehicle.MaxPayloadKg), ("volume", size is null ? decimal.MaxValue :
            (decimal)size.LengthMm * size.WidthMm * size.HeightMm / 1_000_000_000m),
            ("start", trip.StartForCalculation), ("end", trip.LatestEnd), ("line", geojson),
            ("radius", (double)trip.SearchRadiusMeters), ("count", count), ("probe", count * 4));
        if (cursor is not null) Sql.Bind(cmd, ("window", cursor.WindowEnd), ("id", cursor.Id));
        var sqlStarted = Stopwatch.GetTimestamp();
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var result = new List<CandidateKey>(count);
            while (await reader.ReadAsync(ct)) result.Add(new(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetInt64(2)));
            return result;
        }
        finally { MatchingMetrics.RecordStage("candidate_sql", sqlStarted); }
    }
}

internal static class Sql
{
    internal static void Bind(NpgsqlCommand cmd, params (string Name, object? Value)[] parameters)
    {
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
}
