using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace WayCargo.Tracking.Infrastructure;

// The SQL migration owns the schema. Runtime queries run through parameterized Npgsql commands.
public sealed class TrackingDbContext(DbContextOptions<TrackingDbContext> options) : DbContext(options);

[DbContext(typeof(TrackingDbContext))]
public sealed class TrackingModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) { }
}

[DbContext(typeof(TrackingDbContext))]
[Migration("20261209000000_InitialTracking")]
public sealed class InitialTracking : Migration
{
    private const string PositionColumns = """
        client_sample_id uuid NOT NULL,
        recorded_at timestamptz NOT NULL,
        received_at timestamptz NOT NULL,
        location geography(Point,4326) NOT NULL,
        accuracy_meters double precision NOT NULL CHECK (accuracy_meters >= 0 AND accuracy_meters < 'Infinity'),
        speed_mps double precision CHECK (speed_mps >= 0 AND speed_mps < 'Infinity'),
        heading_degrees double precision CHECK (heading_degrees >= 0 AND heading_degrees < 360)
        """;

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($"""
        CREATE TABLE tracking.samples (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            trip_id uuid NOT NULL,
            {PositionColumns},
            UNIQUE (trip_id, client_sample_id)
        );
        CREATE INDEX ix_samples_trip_recorded ON tracking.samples (trip_id, recorded_at DESC, id DESC);
        CREATE INDEX ix_samples_retention ON tracking.samples (recorded_at);
        CREATE TABLE tracking.latest_positions (
            trip_id uuid PRIMARY KEY,
            id bigint NOT NULL,
            {PositionColumns}
        );
        CREATE INDEX ix_latest_retention ON tracking.latest_positions (recorded_at);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE tracking.latest_positions, tracking.samples;");
}
