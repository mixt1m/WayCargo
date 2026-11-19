using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

namespace WayCargo.Cargo.Infrastructure;

// Owns only the migration history of the cargo schema; reads and writes use parameterized SQL.
public sealed class CargoDbContext(DbContextOptions<CargoDbContext> options) : DbContext(options)
{
    public const string Schema = "cargo";

    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", Schema));
}

[DbContext(typeof(CargoDbContext))]
[Migration("20261209200000_InitialCargo")]
public sealed class InitialCargo : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SCHEMA IF NOT EXISTS cargo;

        CREATE TABLE cargo.listings (
            id uuid CONSTRAINT pk_listings PRIMARY KEY,
            owner_id uuid NOT NULL,
            version bigint NOT NULL CONSTRAINT ck_listings_version CHECK (version > 0),
            state text NOT NULL CONSTRAINT ck_listings_state
                CHECK (state IN ('Draft','Published','Assigned','Completed','Cancelled','Expired')),
            title varchar(120) NOT NULL CONSTRAINT ck_listings_title CHECK (length(btrim(title)) > 0),
            description varchar(2000),
            pickup_location geography(Point,4326) NOT NULL,
            pickup_address varchar(300) NOT NULL,
            pickup_locality varchar(100) NOT NULL,
            pickup_time_zone varchar(64) NOT NULL,
            pickup_start timestamptz NOT NULL,
            pickup_end timestamptz NOT NULL,
            pickup_service_seconds bigint NOT NULL,
            delivery_location geography(Point,4326) NOT NULL,
            delivery_address varchar(300) NOT NULL,
            delivery_locality varchar(100) NOT NULL,
            delivery_time_zone varchar(64) NOT NULL,
            delivery_start timestamptz NOT NULL,
            delivery_end timestamptz NOT NULL,
            delivery_service_seconds bigint NOT NULL,
            price_amount numeric(18,2) NOT NULL CONSTRAINT ck_listings_price CHECK (price_amount > 0),
            price_currency char(3) NOT NULL CONSTRAINT ck_listings_currency CHECK (price_currency = 'RUB'),
            total_mass_kg numeric(18,3) NOT NULL CONSTRAINT ck_listings_mass CHECK (total_mass_kg > 0),
            total_volume_m3 numeric(28,9) NOT NULL CONSTRAINT ck_listings_volume CHECK (total_volume_m3 >= 0),
            piece_count integer NOT NULL CONSTRAINT ck_listings_pieces CHECK (piece_count BETWEEN 1 AND 500),
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL,
            published_at timestamptz,
            expires_at timestamptz,
            assigned_order_id uuid,
            CONSTRAINT ck_listings_pickup_window CHECK (pickup_start < pickup_end),
            CONSTRAINT ck_listings_delivery_window CHECK (delivery_start < delivery_end),
            CONSTRAINT ck_listings_service CHECK (pickup_service_seconds BETWEEN 0 AND 86400
                AND delivery_service_seconds BETWEEN 0 AND 86400),
            CONSTRAINT ck_listings_published CHECK (state IN ('Draft','Cancelled')
                OR (published_at IS NOT NULL AND expires_at IS NOT NULL)),
            CONSTRAINT ck_listings_order CHECK ((state IN ('Assigned','Completed')) = (assigned_order_id IS NOT NULL))
        );
        CREATE INDEX ix_listings_owner_state ON cargo.listings (owner_id, state, id);
        CREATE INDEX ix_listings_published ON cargo.listings (id) WHERE state = 'Published';
        CREATE INDEX ix_listings_expiring ON cargo.listings (expires_at, id) WHERE state = 'Published';

        CREATE TABLE cargo.items (
            id uuid CONSTRAINT pk_items PRIMARY KEY,
            cargo_id uuid NOT NULL CONSTRAINT fk_items_listings REFERENCES cargo.listings (id) ON DELETE CASCADE,
            position integer NOT NULL CONSTRAINT ck_items_position CHECK (position >= 0),
            quantity integer NOT NULL CONSTRAINT ck_items_quantity CHECK (quantity BETWEEN 1 AND 500),
            shape varchar(32) NOT NULL,
            length_mm integer,
            width_mm integer,
            height_mm integer,
            mass_kg numeric(18,3) NOT NULL CONSTRAINT ck_items_mass CHECK (mass_kg > 0),
            volume_m3 numeric(28,9) NOT NULL CONSTRAINT ck_items_volume CHECK (volume_m3 >= 0),
            declared_volume_m3 numeric(28,9),
            allowed_orientations text[] NOT NULL
                CONSTRAINT ck_items_orientations CHECK (cardinality(allowed_orientations) BETWEEN 1 AND 6),
            stackable boolean NOT NULL,
            max_top_mass_kg numeric(18,3),
            uniform_mass boolean NOT NULL,
            min_celsius numeric(4,1),
            max_celsius numeric(4,1),
            tags text[] NOT NULL,
            incompatible_tags text[] NOT NULL,
            constraints_known boolean NOT NULL,
            piece_ids uuid[] NOT NULL CONSTRAINT ck_items_piece_ids CHECK (cardinality(piece_ids) = quantity),
            CONSTRAINT ux_items_position UNIQUE (cargo_id, position),
            CONSTRAINT ck_items_size CHECK ((length_mm IS NULL AND width_mm IS NULL AND height_mm IS NULL)
                OR (length_mm > 0 AND width_mm > 0 AND height_mm > 0)),
            CONSTRAINT ck_items_temperature CHECK ((min_celsius IS NULL) = (max_celsius IS NULL)
                AND (min_celsius IS NULL OR min_celsius <= max_celsius)),
            CONSTRAINT ck_items_top_mass CHECK (max_top_mass_kg IS NULL OR (stackable AND max_top_mass_kg >= 0))
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE IF EXISTS cargo.items;
        DROP TABLE IF EXISTS cargo.listings;
        """);
}
