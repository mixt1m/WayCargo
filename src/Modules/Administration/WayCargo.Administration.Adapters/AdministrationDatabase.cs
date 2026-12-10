using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

namespace WayCargo.Administration.Infrastructure;

public sealed class AdministrationDbContext(DbContextOptions<AdministrationDbContext> options) : DbContext(options)
{
    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "administration"));
}

[DbContext(typeof(AdministrationDbContext))]
[Migration("20261211000300_InitialAdministration")]
public sealed class InitialAdministration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE administration.disputes (
            id uuid PRIMARY KEY,
            order_id uuid NOT NULL,
            driver_id uuid NOT NULL,
            shipper_id uuid NOT NULL,
            opened_by uuid NOT NULL,
            opened_at timestamptz NOT NULL,
            reason varchar(1000) NOT NULL,
            evidence_ids uuid[] NOT NULL,
            version bigint NOT NULL CHECK (version IN (1,2)),
            resolved_by uuid,
            resolved_at timestamptz,
            resolution varchar(1000),
            CHECK ((version=2) = (resolved_by IS NOT NULL AND resolved_at IS NOT NULL AND resolution IS NOT NULL))
        );
        CREATE UNIQUE INDEX ux_open_dispute ON administration.disputes(order_id) WHERE resolved_at IS NULL;
        CREATE INDEX ix_disputes_opened ON administration.disputes(opened_at DESC,id DESC);

        CREATE TABLE administration.audit (
            id uuid PRIMARY KEY,
            actor_id uuid NOT NULL,
            operation text NOT NULL,
            resource_id uuid NOT NULL,
            reason varchar(1000) NOT NULL,
            correlation_id uuid NOT NULL,
            occurred_at timestamptz NOT NULL
        );
        CREATE INDEX ix_audit_time ON administration.audit(occurred_at DESC,id DESC);
        CREATE FUNCTION administration.audit_is_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            RAISE EXCEPTION 'Administrative audit is append-only.';
        END;
        $$;
        CREATE TRIGGER audit_is_append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON administration.audit
            FOR EACH STATEMENT EXECUTE FUNCTION administration.audit_is_append_only();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE administration.audit;
        DROP FUNCTION administration.audit_is_append_only();
        DROP TABLE administration.disputes;
        """);
}
