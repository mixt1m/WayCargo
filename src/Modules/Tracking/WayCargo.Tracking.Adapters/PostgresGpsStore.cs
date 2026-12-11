using Npgsql;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Tracking.Application;

namespace WayCargo.Tracking.Infrastructure;

public sealed class PostgresGpsStore(NpgsqlDataSource dataSource, PostgresUnitOfWork transaction) : IGpsStore
{
    private const string Columns = """
        id, client_sample_id, recorded_at, received_at, ST_Y(location::geometry), ST_X(location::geometry),
        accuracy_meters, speed_mps, heading_degrees
        """;

    public async Task<int> AppendAsync(Guid tripId, IReadOnlyList<GpsSample> samples, DateTimeOffset receivedAt,
        CancellationToken ct)
    {
        // Stable key order prevents conflicting batches from acquiring unique-index locks in opposite order.
        var unique = samples.DistinctBy(sample => sample.ClientSampleId).ToArray();
        await using var command = transaction.CreateCommand("""
            WITH inserted AS (
                INSERT INTO tracking.samples
                    (trip_id, client_sample_id, recorded_at, received_at, location, accuracy_meters, speed_mps, heading_degrees)
                SELECT @trip, client_id, recorded_at, @received, ST_SetSRID(ST_MakePoint(lon, lat), 4326)::geography,
                    accuracy, speed, heading
                FROM unnest(@ids, @times, @lats, @lons, @accuracy, @speed, @heading)
                    AS input(client_id, recorded_at, lat, lon, accuracy, speed, heading)
                ORDER BY client_id
                ON CONFLICT (trip_id, client_sample_id) DO NOTHING
                RETURNING trip_id, id, client_sample_id, recorded_at, received_at, location,
                    accuracy_meters, speed_mps, heading_degrees
            ), promoted AS (
                INSERT INTO tracking.latest_positions AS current
                    (trip_id, id, client_sample_id, recorded_at, received_at, location, accuracy_meters, speed_mps, heading_degrees)
                SELECT trip_id, id, client_sample_id, recorded_at, received_at, location, accuracy_meters, speed_mps, heading_degrees
                FROM inserted ORDER BY recorded_at DESC, id DESC LIMIT 1
                ON CONFLICT (trip_id) DO UPDATE SET
                    (id, client_sample_id, recorded_at, received_at, location, accuracy_meters, speed_mps, heading_degrees) =
                    (excluded.id, excluded.client_sample_id, excluded.recorded_at, excluded.received_at, excluded.location,
                    excluded.accuracy_meters, excluded.speed_mps, excluded.heading_degrees)
                WHERE (excluded.recorded_at, excluded.id) > (current.recorded_at, current.id)
            )
            SELECT count(*)::integer FROM inserted
            """);
        command.Parameters.AddWithValue("trip", tripId);
        command.Parameters.AddWithValue("received", receivedAt);
        command.Parameters.AddWithValue("ids", unique.Select(sample => sample.ClientSampleId).ToArray());
        command.Parameters.AddWithValue("times", unique.Select(sample => sample.RecordedAt).ToArray());
        command.Parameters.AddWithValue("lats", unique.Select(sample => sample.Latitude).ToArray());
        command.Parameters.AddWithValue("lons", unique.Select(sample => sample.Longitude).ToArray());
        command.Parameters.AddWithValue("accuracy", unique.Select(sample => sample.AccuracyMeters).ToArray());
        command.Parameters.AddWithValue("speed", unique.Select(sample => sample.SpeedMetersPerSecond).ToArray());
        command.Parameters.AddWithValue("heading", unique.Select(sample => sample.HeadingDegrees).ToArray());
        return (int)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<GpsPosition?> LatestAsync(Guid tripId, Window window, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"""
            WITH visible_latest AS (
                SELECT {Columns} FROM tracking.latest_positions
                WHERE trip_id=@trip AND recorded_at BETWEEN @start AND @end
            )
            SELECT * FROM visible_latest
            UNION ALL
            (
                SELECT {Columns} FROM tracking.samples
                WHERE trip_id=@trip AND recorded_at BETWEEN @start AND @end
                    AND NOT EXISTS (SELECT 1 FROM visible_latest)
                ORDER BY recorded_at DESC, id DESC LIMIT 1
            )
            """);
        BindWindow(command, tripId, window);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<GpsPosition>> HistoryAsync(Guid tripId, Window window, HistoryCursor? before,
        int limit, CancellationToken ct)
    {
        const string cursorPredicate = "AND (recorded_at, id) < (@before, @id)";
        await using var command = dataSource.CreateCommand($"""
            SELECT {Columns} FROM tracking.samples
            WHERE trip_id=@trip AND recorded_at BETWEEN @start AND @end
            {(before is null ? "" : cursorPredicate)}
            ORDER BY recorded_at DESC, id DESC LIMIT @limit
            """);
        BindWindow(command, tripId, window);
        command.Parameters.AddWithValue("limit", limit);
        if (before is not null)
        {
            command.Parameters.AddWithValue("before", before.RecordedAt);
            command.Parameters.AddWithValue("id", before.Id);
        }
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<GpsPosition>(limit);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(Read(reader));
        }
        return rows;
    }

    public async Task<int> DeleteExpiredAsync(DateTimeOffset cutoff, int limit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            WITH samples AS (
                DELETE FROM tracking.samples WHERE id IN (
                    SELECT id FROM tracking.samples WHERE recorded_at < @cutoff
                    ORDER BY recorded_at LIMIT @limit FOR UPDATE SKIP LOCKED
                ) RETURNING id
            ), positions AS (
                DELETE FROM tracking.latest_positions WHERE trip_id IN (
                    SELECT trip_id FROM tracking.latest_positions WHERE recorded_at < @cutoff
                    ORDER BY recorded_at LIMIT @limit FOR UPDATE SKIP LOCKED
                ) RETURNING trip_id
            )
            SELECT greatest((SELECT count(*) FROM samples), (SELECT count(*) FROM positions))::integer
            """);
        command.Parameters.AddWithValue("cutoff", cutoff);
        command.Parameters.AddWithValue("limit", limit);
        return (int)(await command.ExecuteScalarAsync(ct))!;
    }

    private static void BindWindow(NpgsqlCommand command, Guid tripId, Window window)
    {
        command.Parameters.AddWithValue("trip", tripId);
        command.Parameters.AddWithValue("start", window.Start.ToUniversalTime());
        command.Parameters.AddWithValue("end", window.End.ToUniversalTime());
    }

    private static GpsPosition Read(NpgsqlDataReader reader) => new(reader.GetInt64(0), reader.GetGuid(1),
        reader.GetFieldValue<DateTimeOffset>(2), reader.GetFieldValue<DateTimeOffset>(3),
        new Point(reader.GetDouble(4), reader.GetDouble(5)), reader.GetDouble(6),
        reader.IsDBNull(7) ? null : reader.GetDouble(7), reader.IsDBNull(8) ? null : reader.GetDouble(8));
}
