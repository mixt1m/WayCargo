using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

namespace WayCargo.BuildingBlocks.Persistence.Postgres;

// Owns the platform schema: idempotency results, Outbox and Inbox. Rows are
// written with plain Npgsql commands in the module transaction; EF only migrates.
public sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> options) : DbContext(options)
{
    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "platform"));
}

[DbContext(typeof(PlatformDbContext))]
[Migration("20261209120000_InitialPlatform")]
public sealed class InitialPlatform : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SCHEMA IF NOT EXISTS platform;
        CREATE TABLE platform.idempotency (
            actor_id uuid NOT NULL,
            operation text NOT NULL CHECK (length(operation) BETWEEN 1 AND 100),
            idempotency_key text NOT NULL CHECK (length(idempotency_key) BETWEEN 1 AND 128),
            request_hash text NOT NULL CHECK (length(request_hash) BETWEEN 1 AND 128),
            response jsonb,
            created_at timestamptz NOT NULL,
            completed_at timestamptz,
            CONSTRAINT pk_idempotency PRIMARY KEY (actor_id, operation, idempotency_key),
            CONSTRAINT ck_idempotency_completed CHECK ((response IS NULL) = (completed_at IS NULL))
        );
        CREATE INDEX ix_idempotency_created_at ON platform.idempotency (created_at);
        CREATE TABLE platform.outbox (
            position bigint GENERATED ALWAYS AS IDENTITY,
            message_id uuid NOT NULL,
            routing_key text NOT NULL CHECK (length(routing_key) BETWEEN 1 AND 255),
            aggregate_id uuid,
            aggregate_version bigint CHECK (aggregate_version > 0),
            correlation_id uuid,
            body text NOT NULL CHECK (length(body) BETWEEN 2 AND 1048576),
            created_at timestamptz NOT NULL,
            available_at timestamptz NOT NULL,
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            lease_owner uuid,
            lease_until timestamptz,
            published_at timestamptz,
            last_error text CHECK (length(last_error) <= 200),
            CONSTRAINT pk_outbox PRIMARY KEY (position),
            CONSTRAINT ux_outbox_message_id UNIQUE (message_id),
            CONSTRAINT ck_outbox_lease CHECK ((lease_owner IS NULL) = (lease_until IS NULL))
        );
        CREATE INDEX ix_outbox_pending ON platform.outbox (available_at, position) WHERE published_at IS NULL;
        CREATE TABLE platform.inbox (
            consumer text NOT NULL CHECK (length(consumer) BETWEEN 1 AND 100),
            event_id uuid NOT NULL,
            processed_at timestamptz NOT NULL,
            CONSTRAINT pk_inbox PRIMARY KEY (consumer, event_id)
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE platform.inbox, platform.outbox, platform.idempotency;
        """);
}
