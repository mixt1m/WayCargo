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
