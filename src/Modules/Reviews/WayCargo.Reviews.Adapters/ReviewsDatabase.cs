using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

namespace WayCargo.Reviews.Infrastructure;

public sealed class ReviewsDbContext(DbContextOptions<ReviewsDbContext> options) : DbContext(options)
{
    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "reviews"));
}

[DbContext(typeof(ReviewsDbContext))]
[Migration("20261211000200_InitialReviews")]
public sealed class InitialReviews : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE reviews.reviews (
            id uuid PRIMARY KEY,
            order_id uuid NOT NULL UNIQUE,
            shipper_id uuid NOT NULL,
            driver_id uuid NOT NULL,
            rating integer NOT NULL CHECK (rating BETWEEN 1 AND 5),
            comment varchar(2000),
            created_at timestamptz NOT NULL,
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            hidden boolean NOT NULL DEFAULT false
        );
        CREATE INDEX ix_reviews_public ON reviews.reviews(driver_id,created_at DESC,id DESC) INCLUDE (rating)
            WHERE NOT hidden;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE reviews.reviews");
}

[DbContext(typeof(ReviewsDbContext))]
[Migration("20261213000100_BilateralReviews")]
public sealed class BilateralReviews : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE reviews.reviews RENAME COLUMN shipper_id TO author_id;
        ALTER TABLE reviews.reviews RENAME COLUMN driver_id TO recipient_id;
        ALTER TABLE reviews.reviews ADD COLUMN recipient_role text NOT NULL DEFAULT 'Driver';
        ALTER TABLE reviews.reviews
            ALTER COLUMN recipient_role DROP DEFAULT,
            DROP CONSTRAINT reviews_order_id_key,
            ADD CONSTRAINT ck_reviews_recipient_role CHECK (recipient_role IN ('Driver','Shipper')),
            ADD CONSTRAINT uq_reviews_order_recipient_role UNIQUE (order_id,recipient_role);
        DROP INDEX reviews.ix_reviews_public;
        CREATE INDEX ix_reviews_public
            ON reviews.reviews(recipient_id,recipient_role,created_at DESC,id DESC) INCLUDE (rating) WHERE NOT hidden;
        CREATE INDEX ix_reviews_admin ON reviews.reviews(created_at DESC,id DESC);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM reviews.reviews WHERE recipient_role = 'Shipper') THEN
                RAISE EXCEPTION 'Cannot downgrade Reviews while reviews of shippers exist';
            END IF;
        END $$;
        DROP INDEX reviews.ix_reviews_admin;
        DROP INDEX reviews.ix_reviews_public;
        ALTER TABLE reviews.reviews
            DROP CONSTRAINT uq_reviews_order_recipient_role,
            DROP COLUMN recipient_role,
            ADD CONSTRAINT reviews_order_id_key UNIQUE (order_id);
        ALTER TABLE reviews.reviews RENAME COLUMN author_id TO shipper_id;
        ALTER TABLE reviews.reviews RENAME COLUMN recipient_id TO driver_id;
        CREATE INDEX ix_reviews_public ON reviews.reviews(driver_id,created_at DESC,id DESC) INCLUDE (rating)
            WHERE NOT hidden;
        """);
}
