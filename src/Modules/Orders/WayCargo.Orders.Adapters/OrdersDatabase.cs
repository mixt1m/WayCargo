using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

namespace WayCargo.Orders.Infrastructure;

public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options)
{
    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "orders"));
}

[DbContext(typeof(OrdersDbContext))]
[Migration("20261210000100_InitialOrders")]
public sealed class InitialOrders : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SCHEMA IF NOT EXISTS orders;
        CREATE TABLE orders.transport_applications (
            id uuid PRIMARY KEY, version bigint NOT NULL CHECK (version > 0),
            cargo_id uuid NOT NULL, trip_id uuid NOT NULL, driver_id uuid NOT NULL, shipper_id uuid NOT NULL,
            recommendation_id uuid NOT NULL, cargo_version bigint NOT NULL CHECK (cargo_version > 0),
            state text NOT NULL CHECK (state IN ('Pending','Approved','Rejected','Withdrawn','Expired','Invalidated')),
            created_at timestamptz NOT NULL, expires_at timestamptz NOT NULL CHECK (expires_at > created_at),
            submitted jsonb NOT NULL CHECK (jsonb_typeof(submitted) = 'object'),
            eligibility jsonb NOT NULL CHECK (jsonb_typeof(eligibility) = 'object'),
            order_id uuid, reason varchar(1000),
            CHECK ((state = 'Approved') = (order_id IS NOT NULL)),
            CHECK (state NOT IN ('Expired','Rejected','Invalidated') OR (reason IS NOT NULL AND length(btrim(reason)) > 0))
        );
        CREATE UNIQUE INDEX ux_pending_trip ON orders.transport_applications(trip_id) WHERE state = 'Pending';
        CREATE UNIQUE INDEX ux_pending_driver_cargo ON orders.transport_applications(driver_id,cargo_id) WHERE state = 'Pending';
        CREATE INDEX ix_application_cargo ON orders.transport_applications(cargo_id,id);
        CREATE INDEX ix_application_driver ON orders.transport_applications(driver_id,id);
        CREATE INDEX ix_application_expiry ON orders.transport_applications(expires_at,id) WHERE state = 'Pending';
        CREATE TABLE orders.orders (
            id uuid PRIMARY KEY, application_id uuid NOT NULL UNIQUE REFERENCES orders.transport_applications(id),
            cargo_id uuid NOT NULL, trip_id uuid NOT NULL, driver_id uuid NOT NULL, shipper_id uuid NOT NULL,
            version bigint NOT NULL CHECK (version > 0),
            state text NOT NULL CHECK (state IN ('Confirmed','Loaded','InTransit','Delivered','Closed','Cancelled')),
            confirmed_at timestamptz NOT NULL, snapshot jsonb NOT NULL CHECK (jsonb_typeof(snapshot) = 'object')
        );
        CREATE UNIQUE INDEX ux_order_active_cargo ON orders.orders(cargo_id) WHERE state <> 'Cancelled';
        CREATE INDEX ix_order_driver ON orders.orders(driver_id,id);
        CREATE INDEX ix_order_shipper ON orders.orders(shipper_id,id);
        CREATE TABLE orders.application_history (
            application_id uuid NOT NULL REFERENCES orders.transport_applications(id), version bigint NOT NULL CHECK (version > 0),
            state text NOT NULL, occurred_at timestamptz NOT NULL, actor_id uuid, reason varchar(1000),
            PRIMARY KEY(application_id,version)
        );
        CREATE TABLE orders.order_history (
            order_id uuid NOT NULL REFERENCES orders.orders(id), version bigint NOT NULL CHECK (version > 0),
            state text NOT NULL, occurred_at timestamptz NOT NULL, actor_id uuid NOT NULL, reason varchar(1000),
            PRIMARY KEY(order_id,version)
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE orders.order_history;
        DROP TABLE orders.application_history;
        DROP TABLE orders.orders;
        DROP TABLE orders.transport_applications;
        """);
}
