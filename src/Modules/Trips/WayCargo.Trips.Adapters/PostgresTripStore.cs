using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Trips.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Infrastructure;

public interface ITripsPostgresScope
{
    DbTransaction? CurrentTransaction { get; }
}

internal sealed class PostgresTripStore(IDbContextFactory<TripsDbContext> contexts, ITripsPostgresScope scope)
    : ITripStore, ITripAvailabilityReader
{
    public async Task<Trip?> GetAsync(Guid id, ReadMode mode, CancellationToken ct)
    {
        await using var db = await OpenAsync(mode == ReadMode.ForUpdate, ct);
        if (mode == ReadMode.Snapshot)
        {
            var row = await db.Trips.AsNoTracking().SingleOrDefaultAsync(trip => trip.Id == id, ct);
            return row is null ? null : Restore(row);
        }

        var rows = await db.Trips.FromSql($"SELECT * FROM trips.trips WHERE id = {id} FOR UPDATE")
            .AsNoTracking().ToListAsync(ct);
        return rows.Count == 0 ? null : Restore(rows[0]);
    }

    public async Task<ImmutableArray<TripListItem>> ListAsync(Guid driverId, Guid? after, int limit, CancellationToken ct)
    {
        await using var db = await OpenAsync(false, ct);
        var cursor = after ?? Guid.Empty;
        var rows = await db.Database.SqlQuery<TripListRow>($$"""
            SELECT id AS "Id", vehicle_id AS "VehicleId", version AS "Version", state AS "State",
              departure AS "Departure", latest_end AS "LatestEnd",
              snapshot->'input'->'stops'->0->'visit'->'place'->>'displayAddress' AS "Origin",
              COALESCE(snapshot->'plan'->'stops'->(-1)->'stop'->'visit'->'place'->>'displayAddress',
                snapshot->'input'->'stops'->(-1)->'visit'->'place'->>'displayAddress') AS "Destination"
            FROM trips.trips WHERE driver_id = {{driverId}} AND id > {{cursor}}
            ORDER BY id LIMIT {{limit}}
            """).ToListAsync(ct);
        return [.. rows.Select(row => new TripListItem(row.Id, row.VehicleId, row.Version,
            Enum.Parse<TripState>(row.State), row.Departure, row.LatestEnd, row.Origin, row.Destination))];
    }

    private sealed record TripListRow(Guid Id, Guid VehicleId, long Version, string State,
        DateTimeOffset Departure, DateTimeOffset LatestEnd, string Origin, string Destination);

    public async Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct)
    {
        await using var db = await OpenAsync(false, ct);
        return await db.Trips.AnyAsync(trip => trip.VehicleId == vehicleId && trip.HasCommitments &&
            (trip.State == "Planned" || trip.State == "Active"), ct);
    }

    public async Task<TripAvailability> GetAsync(Guid driverId, Guid vehicleId, Window interval, CancellationToken ct)
    {
        await using var db = await OpenAsync(false, ct);
        return await db.Database.SqlQuery<TripAvailability>($"""
            SELECT EXISTS (
              SELECT 1 FROM trips.trips WHERE vehicle_id = {vehicleId} AND state IN ('Planned','Active')
                AND planned_range && tstzrange({interval.Start}, {interval.End}, '[)')
            ) AS "VehicleBusy", EXISTS (
              SELECT 1 FROM trips.trips WHERE driver_id = {driverId} AND state IN ('Planned','Active')
                AND planned_range && tstzrange({interval.Start}, {interval.End}, '[)')
            ) AS "DriverBusy"
            """).SingleAsync(ct);
    }

    public async Task SaveAsync(Trip trip, long? expectedVersion, CancellationToken ct)
    {
        await using var db = await OpenAsync(true, ct);
        var updated = new TripRow
        {
            Id = trip.Id, DriverId = trip.DriverId, VehicleId = trip.VehicleId, Version = trip.Version,
            State = trip.State.ToString(), Departure = trip.Input.Departure, LatestEnd = trip.Input.LatestEnd,
            PlanVersion = trip.Plan?.Version, HasCommitments = !trip.Commitments.IsEmpty,
            Snapshot = JsonSerializer.Serialize(trip, WireJson.Options)
        };

        long? previousPlan = null;
        if (expectedVersion is { } version)
        {
            var existing = await db.Trips.SingleOrDefaultAsync(item => item.Id == trip.Id, ct);
            if (existing is null || existing.Version != version)
            {
                throw new ContractFailure(ErrorCodes.StaleVersion, trip.Id);
            }

            previousPlan = existing.PlanVersion;
            db.Entry(existing).CurrentValues.SetValues(updated);
        }
        else
        {
            db.Trips.Add(updated);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            if (trip.Plan is { } plan && plan.Version != previousPlan)
            {
                await ArchiveAsync(db, trip, plan, ct);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ContractFailure(ErrorCodes.StaleVersion, trip.Id);
        }
        catch (Exception exception) when (ConflictCode(exception, expectedVersion is null && trip.PrimaryOrderId.HasValue) is { } code)
        {
            throw new ContractFailure(code, trip.Id);
        }
    }

    private static string? ConflictCode(Exception exception, bool initialAssignment) =>
        (exception as PostgresException ?? exception.InnerException as PostgresException)?.ConstraintName switch
        {
            "ex_trips_driver_range" => ErrorCodes.DriverBusy,
            "ex_trips_vehicle_range" or "ux_trips_active_vehicle" =>
                initialAssignment ? ErrorCodes.VehicleBusy : ErrorCodes.StateConflict,
            "stop_operations_pkey" => ErrorCodes.StateConflict,
            _ => null
        };

    private static async Task ArchiveAsync(TripsDbContext db, Trip trip, RoutePlanSnapshot plan, CancellationToken ct)
    {
        var geoJson = JsonSerializer.Serialize(GeoJsonMultiLineString.FromLines(plan.Route.Lines), WireJson.Options);
        var snapshot = JsonSerializer.Serialize(plan, WireJson.Options);
        var profile = JsonSerializer.Serialize(trip.AppliedProfile, WireJson.Options);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO trips.route_plans (trip_id,version,geometry,snapshot,truck_profile)
            VALUES ({trip.Id},{plan.Version},ST_SetSRID(ST_GeomFromGeoJSON({geoJson}),4326),
              CAST({snapshot} AS jsonb),CAST({profile} AS jsonb))
            """, ct);

        var stops = plan.Stops.Select((item, index) => new
        {
            sequence = index, stop_id = item.Stop.Id, kind = item.Stop.Kind, state = item.Stop.State,
            order_id = item.Stop.OrderId, actual_at = item.Stop.ActualAt,
            lon = item.Stop.Visit.Place.Location.Longitude, lat = item.Stop.Visit.Place.Location.Latitude,
            window_start = item.Stop.Visit.Window.Start, window_end = item.Stop.Visit.Window.End,
            service_seconds = item.Stop.Visit.ServiceSeconds,
            arrival = item.Arrival, departure = item.Departure
        });
        var stopJson = JsonSerializer.Serialize(stops, WireJson.Options);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO trips.stops
              (trip_id,plan_version,sequence,stop_id,kind,state,order_id,actual_at,location,
               window_start,window_end,service_seconds,arrival,departure)
            SELECT {trip.Id},{plan.Version},sequence,stop_id,kind,state,order_id,actual_at,
              ST_SetSRID(ST_MakePoint(lon,lat),4326)::geography,window_start,window_end,service_seconds,arrival,departure
            FROM jsonb_to_recordset(CAST({stopJson} AS jsonb)) AS s(sequence integer, stop_id uuid,
              kind text, state text, order_id uuid, actual_at timestamptz, lon double precision,
              lat double precision, window_start timestamptz, window_end timestamptz,
              service_seconds bigint, arrival timestamptz, departure timestamptz)
            """, ct);

        if (trip.Packing is { } packing)
        {
            var packingJson = JsonSerializer.Serialize(packing, WireJson.Options);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO trips.packing_plans (trip_id,plan_version,snapshot)
                VALUES ({trip.Id},{plan.Version},CAST({packingJson} AS jsonb))
                """, ct);
        }

        // Completion adds exactly one previously unrecorded operation. Archived versions can repeat
        // earlier completed stops. The same operation may appear in multiple plan versions.
        var last = plan.Stops.LastOrDefault(item => item.Stop.State == StopState.Completed)?.Stop;
        if (last is { OrderId: { } orderId, ActualAt: { } occurredAt } && last.Kind is StopKind.Pickup or StopKind.Delivery)
        {
            var kind = last.Kind.ToString();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO trips.stop_operations (order_id,kind,trip_id,stop_id,occurred_at)
                SELECT {orderId},{kind},{trip.Id},{last.Id},{occurredAt}
                WHERE NOT EXISTS (SELECT 1 FROM trips.stop_operations
                    WHERE order_id = {orderId} AND kind = {kind} AND trip_id = {trip.Id} AND stop_id = {last.Id})
                """, ct);
        }
    }

    private async Task<TripsDbContext> OpenAsync(bool needsTransaction, CancellationToken ct)
    {
        var transaction = scope.CurrentTransaction;
        if (needsTransaction && transaction is null)
        {
            throw new InvalidOperationException("Trips locking reads and writes require the shared transaction.");
        }

        var db = await contexts.CreateDbContextAsync(ct);
        try
        {
            if (transaction is not null)
            {
                if (transaction.Connection is not { } connection || transaction.IsolationLevel != IsolationLevel.ReadCommitted)
                {
                    throw new InvalidOperationException("Trips requires an open READ COMMITTED transaction.");
                }

                db.Database.SetDbConnection(connection);
                await db.Database.UseTransactionAsync(transaction, ct);
            }

            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static Trip Restore(TripRow row) =>
        JsonSerializer.Deserialize<Trip>(row.Snapshot, WireJson.Options) ??
        throw new InvalidOperationException("Missing Trips snapshot.");
}
