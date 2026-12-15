using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Reviews.Infrastructure;
using WayCargo.TestKit;

namespace WayCargo.Orders.Tests;

public sealed class ReviewsMigrationTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    [PostgresFact]
    public async Task LegacyReviewsRetainTheirContentsAndDriverRating()
    {
        await using var context = new ReviewsDbContext(
            TestDatabase.Configure<ReviewsDbContext>(database.DataSource, ReviewsDbContext.Configure));
        await context.GetService<IMigrator>().MigrateAsync("20261211000200_InitialReviews");
        Guid visible = Guid.NewGuid(), hidden = Guid.NewGuid(), shipper = Guid.NewGuid(), driver = Guid.NewGuid();
        Guid visibleOrder = Guid.NewGuid(), hiddenOrder = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        await database.ScalarAsync<object>("""
            INSERT INTO reviews.reviews(id,order_id,shipper_id,driver_id,rating,comment,created_at,version,hidden)
            VALUES ($1,$2,$3,$4,5,'Visible',$5,1,false), ($6,$7,$3,$4,1,'Hidden',$5,2,true)
            """, visible, visibleOrder, shipper, driver, created, hidden, hiddenOrder);
        var oldRating = await database.ScalarAsync<decimal>("""
            SELECT avg(rating) FROM reviews.reviews WHERE driver_id=$1 AND NOT hidden
            """, driver);

        await context.Database.MigrateAsync();
        Assert.Equal(2L, await database.ScalarAsync<long>("""
            SELECT count(*) FROM reviews.reviews WHERE author_id=$3 AND recipient_id=$4 AND created_at=$5
                AND recipient_role='Driver'
                AND ((id=$1 AND order_id=$2 AND rating=5 AND comment='Visible' AND version=1 AND NOT hidden)
                  OR (id=$6 AND order_id=$7 AND rating=1 AND comment='Hidden' AND version=2 AND hidden))
            """, visible, visibleOrder, shipper, driver, created, hidden, hiddenOrder));
        Assert.Equal(oldRating, await database.ScalarAsync<decimal>("""
            SELECT avg(rating) FROM reviews.reviews WHERE recipient_id=$1 AND recipient_role='Driver' AND NOT hidden
            """, driver));

        var reviews = new ReviewStore(new PostgresUnitOfWork(database.DataSource));
        Assert.Null((await reviews.GetSummaryAsync(driver, default)).Average);
    }

    [PostgresFact]
    public async Task EmptyDatabaseMigratesAndUniqueConstraintResolvesIndependentConcurrentInserts()
    {
        await using var empty = new TestDatabase();
        await empty.InitializeAsync();
        await empty.MigrateAsync(source => new ReviewsDbContext(
            TestDatabase.Configure<ReviewsDbContext>(source, ReviewsDbContext.Configure)));
        Guid order = Guid.NewGuid(), shipper = Guid.NewGuid(), driver = Guid.NewGuid();
        async Task<bool> Write(Guid author, Guid recipient, string role)
        {
            try
            {
                await empty.ScalarAsync<object>("""
                    INSERT INTO reviews.reviews(id,order_id,author_id,recipient_id,recipient_role,rating,created_at)
                    VALUES ($1,$2,$3,$4,$5,4,clock_timestamp())
                    """, Guid.NewGuid(), order, author, recipient, role);
                return true;
            }
            catch (Npgsql.PostgresException exception) when (exception.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
            {
                Assert.Equal("uq_reviews_order_recipient_role", exception.ConstraintName);
                return false;
            }
        }

        var writes = await Task.WhenAll(Write(shipper, driver, "Driver"), Write(shipper, driver, "Driver"),
            Write(driver, shipper, "Shipper"), Write(driver, shipper, "Shipper"));
        Assert.Single(writes[..2], result => result);
        Assert.Single(writes[2..], result => result);
        Assert.Equal(2L, await empty.ScalarAsync<long>("SELECT count(*) FROM reviews.reviews WHERE order_id=$1", order));
    }
}
