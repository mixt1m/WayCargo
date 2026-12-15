using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

using WayCargo.Matching.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

public sealed class MatchingDbContext(DbContextOptions<MatchingDbContext> options) : DbContext(options);

// The host's outbox adapter uses the caller's open transaction. Returning means
// the command was appended durably, never that it was sent directly to the broker.
public interface IMatchingOutbox
{
    Task AppendAsync(ComputeMatching command, NpgsqlTransaction transaction, CancellationToken ct);
}

[DbContext(typeof(MatchingDbContext))]
[Migration("20261209010000_InitialMatching")]
public sealed class InitialMatching : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SCHEMA IF NOT EXISTS matching;
        CREATE TABLE matching.cargo_candidates (
            cargo_id uuid PRIMARY KEY, version bigint NOT NULL CHECK(version > 0),
            published boolean NOT NULL, expires_at timestamptz, pickup geography(Point,4326),
            dropoff geography(Point,4326), mass_kg numeric, volume_m3 numeric,
            pickup_end timestamptz, delivery_start timestamptz,
            short_side integer, middle_side integer, long_side integer, min_temp numeric, max_temp numeric,
            CHECK (NOT published OR (pickup IS NOT NULL AND dropoff IS NOT NULL AND expires_at IS NOT NULL
              AND pickup_end IS NOT NULL AND delivery_start IS NOT NULL AND mass_kg IS NOT NULL AND volume_m3 IS NOT NULL))
        );
        CREATE INDEX ix_candidates_pickup ON matching.cargo_candidates USING gist(pickup) WHERE published;
        CREATE INDEX ix_candidates_dropoff ON matching.cargo_candidates USING gist(dropoff) WHERE published;
        CREATE INDEX ix_candidates_page ON matching.cargo_candidates(pickup_end,cargo_id) WHERE published;
        CREATE TABLE matching.jobs (
            id uuid PRIMARY KEY, driver_id uuid NOT NULL, trip_id uuid NOT NULL,
            trip_version bigint NOT NULL, vehicle_version bigint NOT NULL,
            version bigint NOT NULL DEFAULT 1, state text NOT NULL DEFAULT 'Queued'
              CHECK(state IN ('Queued','Running','Partial','Completed','Cancelled','Failed')),
            reason text, processed integer NOT NULL DEFAULT 0, rejected jsonb NOT NULL DEFAULT '{}',
            last_window timestamptz, last_cargo uuid, lease uuid, lease_until timestamptz, settings jsonb,
            CHECK ((last_window IS NULL) = (last_cargo IS NULL))
        );
        CREATE TABLE matching.recommendations (
            id uuid PRIMARY KEY, job_id uuid NOT NULL REFERENCES matching.jobs(id), cargo_id uuid NOT NULL,
            cargo_version bigint NOT NULL, valid_until timestamptz NOT NULL, profit numeric,
            extra_seconds bigint NOT NULL, extra_meters bigint NOT NULL, snapshot jsonb NOT NULL, summary jsonb NOT NULL,
            UNIQUE(job_id,cargo_id,cargo_version)
        );
        CREATE INDEX ix_recommendations_rank ON matching.recommendations
          (job_id,profit DESC NULLS LAST,extra_seconds,extra_meters,cargo_id,id);
        CREATE TABLE matching.command_results (
            driver_id uuid NOT NULL, key text NOT NULL, request text NOT NULL, response jsonb NOT NULL,
            PRIMARY KEY(driver_id,key)
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE matching.command_results, matching.recommendations, matching.jobs, matching.cargo_candidates;
        """);
}

[DbContext(typeof(MatchingDbContext))]
[Migration("20261211000200_IndexExpiredMatchingLeases")]
public sealed class IndexExpiredMatchingLeases : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE INDEX ix_matching_job_expired_lease ON matching.jobs(lease_until, id) WHERE state='Running';
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP INDEX matching.ix_matching_job_expired_lease;
        """);
}

[DbContext(typeof(MatchingDbContext))]
[Migration("20261211000300_MatchingInputInvalidation")]
public sealed class MatchingInputInvalidation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE matching.jobs ADD COLUMN vehicle_id uuid,
            ADD COLUMN inputs_invalidated boolean NOT NULL DEFAULT false;

        -- Historical jobs with recommendations already have the vehicle in their immutable snapshot.
        UPDATE matching.jobs j SET vehicle_id = r.vehicle_id
        FROM (
            SELECT DISTINCT ON (job_id) job_id, (snapshot #>> '{terms,vehicleId}')::uuid AS vehicle_id
            FROM matching.recommendations ORDER BY job_id, id
        ) r WHERE j.id = r.job_id;

        CREATE INDEX ix_matching_jobs_vehicle_version ON matching.jobs(vehicle_id, vehicle_version)
            WHERE NOT inputs_invalidated;
        CREATE INDEX ix_matching_jobs_trip_version ON matching.jobs(trip_id, trip_version)
            WHERE NOT inputs_invalidated;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP INDEX matching.ix_matching_jobs_vehicle_version, matching.ix_matching_jobs_trip_version;
        ALTER TABLE matching.jobs DROP COLUMN vehicle_id, DROP COLUMN inputs_invalidated;
        """);
}

[DbContext(typeof(MatchingDbContext))]
[Migration("20261213000100_ManualRecommendations")]
public sealed class ManualRecommendations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE matching.recommendations ALTER COLUMN job_id DROP NOT NULL,
            ADD COLUMN manual_driver_id uuid,
            ADD COLUMN manual_key text,
            ADD CONSTRAINT ck_matching_recommendation_origin CHECK (
                (job_id IS NOT NULL AND manual_driver_id IS NULL AND manual_key IS NULL)
                OR (job_id IS NULL AND manual_driver_id IS NOT NULL AND manual_key IS NOT NULL)),
            ADD CONSTRAINT uq_matching_manual_command UNIQUE (manual_driver_id, manual_key);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- SET NOT NULL deliberately blocks downgrade when manual recommendations exist.
        ALTER TABLE matching.recommendations ALTER COLUMN job_id SET NOT NULL,
            DROP CONSTRAINT ck_matching_recommendation_origin,
            DROP CONSTRAINT uq_matching_manual_command,
            DROP COLUMN manual_driver_id, DROP COLUMN manual_key;
        """);
}

[DbContext(typeof(MatchingDbContext))]
[Migration("20261213000200_PrimaryCargoCalculations")]
public sealed class PrimaryCargoCalculations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE matching.primary_cargo_calculations (
            id uuid PRIMARY KEY,
            driver_id uuid NOT NULL,
            idempotency_key varchar(128) NOT NULL,
            request_hash text NOT NULL,
            valid_until timestamptz NOT NULL,
            snapshot jsonb NOT NULL,
            UNIQUE(driver_id, idempotency_key)
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE matching.primary_cargo_calculations;");
}
