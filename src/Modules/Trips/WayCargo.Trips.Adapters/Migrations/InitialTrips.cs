using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace WayCargo.Trips.Infrastructure.Migrations;

[DbContext(typeof(TripsDbContext))]
[Migration("20261209000000_InitialTrips")]
public sealed class InitialTrips : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SCHEMA IF NOT EXISTS trips;
        CREATE TABLE trips.trips (
          id uuid PRIMARY KEY,
          driver_id uuid NOT NULL,
          vehicle_id uuid NOT NULL,
          version bigint NOT NULL CHECK (version > 0),
          state text NOT NULL CHECK (state IN ('Draft','Planned','Active','Completed','Cancelled')),
          departure timestamptz NOT NULL,
          latest_end timestamptz NOT NULL,
          planned_range tstzrange GENERATED ALWAYS AS (tstzrange(departure, latest_end, '[)')) STORED,
          plan_version bigint CHECK (plan_version > 0),
          has_commitments boolean NOT NULL,
          snapshot jsonb NOT NULL,
          CHECK (departure < latest_end),
          CHECK (state NOT IN ('Planned','Active','Completed') OR plan_version IS NOT NULL),
          CONSTRAINT ex_trips_vehicle_range EXCLUDE USING gist
            (vehicle_id WITH =, planned_range WITH &&) WHERE (state IN ('Planned','Active'))
        );
        CREATE UNIQUE INDEX ux_trips_active_vehicle ON trips.trips (vehicle_id) WHERE state = 'Active';
        CREATE INDEX ix_trips_driver ON trips.trips (driver_id, id);
        CREATE INDEX ix_trips_commitments ON trips.trips (vehicle_id)
          WHERE has_commitments AND state IN ('Planned','Active');
        CREATE TABLE trips.route_plans (
          trip_id uuid NOT NULL REFERENCES trips.trips(id),
          version bigint NOT NULL CHECK (version > 0),
          geometry geometry(MultiLineString,4326) NOT NULL,
          truck_profile jsonb,
          snapshot jsonb NOT NULL,
          PRIMARY KEY (trip_id, version)
        );
        CREATE INDEX ix_trips_route_geometry ON trips.route_plans USING gist (geometry);
        ALTER TABLE trips.trips ADD CONSTRAINT fk_trips_current_plan FOREIGN KEY (id,plan_version)
          REFERENCES trips.route_plans(trip_id,version) DEFERRABLE INITIALLY DEFERRED;
        CREATE TABLE trips.stops (
          trip_id uuid NOT NULL,
          plan_version bigint NOT NULL,
          sequence integer NOT NULL CHECK (sequence >= 0),
          stop_id uuid NOT NULL,
          kind text NOT NULL CHECK (kind IN ('Start','Pickup','Delivery','Break','Waypoint','End')),
          state text NOT NULL CHECK (state IN ('Pending','Arrived','Completed','Skipped')),
          order_id uuid,
          actual_at timestamptz,
          location geography(Point,4326) NOT NULL,
          window_start timestamptz NOT NULL,
          window_end timestamptz NOT NULL CHECK (window_start < window_end),
          service_seconds bigint NOT NULL CHECK (service_seconds >= 0),
          arrival timestamptz NOT NULL,
          departure timestamptz NOT NULL CHECK (arrival <= departure),
          CHECK (state <> 'Completed' OR actual_at IS NOT NULL),
          CHECK ((kind IN ('Pickup','Delivery')) = (order_id IS NOT NULL)),
          PRIMARY KEY (trip_id, plan_version, sequence),
          UNIQUE (trip_id, plan_version, stop_id),
          FOREIGN KEY (trip_id, plan_version) REFERENCES trips.route_plans(trip_id,version)
        );
        CREATE TABLE trips.packing_plans (
          trip_id uuid NOT NULL,
          plan_version bigint NOT NULL,
          snapshot jsonb NOT NULL,
          PRIMARY KEY (trip_id, plan_version),
          FOREIGN KEY (trip_id, plan_version) REFERENCES trips.route_plans(trip_id,version)
        );
        CREATE TABLE trips.stop_operations (
          order_id uuid NOT NULL,
          kind text NOT NULL CHECK (kind IN ('Pickup','Delivery')),
          trip_id uuid NOT NULL REFERENCES trips.trips(id),
          stop_id uuid NOT NULL,
          occurred_at timestamptz NOT NULL,
          PRIMARY KEY (order_id,kind)
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE trips.trips DROP CONSTRAINT fk_trips_current_plan;
        DROP TABLE trips.stop_operations, trips.packing_plans, trips.stops, trips.route_plans, trips.trips;
        """);
}
