using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

using WayCargo.Orders.Infrastructure;
using WayCargo.TestKit;
using WayCargo.Trips.Infrastructure;

namespace WayCargo.Platform.Tests;

public sealed class PrimaryApprovalMigrationTests
{
    [PostgresFact]
    public async Task UpgradePreservesExistingApplicationOrderAndHistory()
    {
        await using var database = new TestDatabase();
        await database.InitializeAsync();
        await using var context = new OrdersDbContext(
            TestDatabase.Configure<OrdersDbContext>(database.DataSource, OrdersDbContext.Configure));
        await context.GetService<IMigrator>().MigrateAsync("20261210000200_OrderLifecycle");
        var application = Guid.NewGuid();
        var order = Guid.NewGuid();
        var trip = Guid.NewGuid();
        var driver = Guid.NewGuid();
        var cargo = Guid.NewGuid();
        var shipper = Guid.NewGuid();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO orders.transport_applications (id,version,cargo_id,trip_id,driver_id,shipper_id,
                recommendation_id,cargo_version,state,created_at,expires_at,submitted,eligibility,order_id)
            VALUES ({application},2,{cargo},{trip},{driver},{shipper},{Guid.NewGuid()},1,'Approved',
                now(), now()+interval '2 hours', jsonb_build_object('historical',true), jsonb_build_object(), {order});
            INSERT INTO orders.orders (id,application_id,cargo_id,trip_id,driver_id,shipper_id,version,state,confirmed_at,snapshot)
            VALUES ({order},{application},{cargo},{trip},{driver},{shipper},1,'Confirmed',now(),jsonb_build_object());
            INSERT INTO orders.application_history (application_id,version,state,occurred_at,actor_id)
            VALUES ({application},1,'Pending',now(),{driver}),({application},2,'Approved',now(),{shipper});
            """);
        await context.Database.MigrateAsync();
        Assert.True(await database.ScalarAsync<bool>("""
            SELECT a.primary_submitted IS NULL AND a.submitted->>'historical'='true' AND a.trip_id=o.trip_id
            FROM orders.transport_applications a JOIN orders.orders o ON o.application_id=a.id WHERE a.id=$1
            """, application));
        Assert.Equal(2L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM orders.application_history WHERE application_id=$1", application));
    }

    [PostgresFact]
    public async Task DriverMigrationDetectsHistoryConflictAndPreservesTripsThenEnforcesHalfOpenInterval()
    {
        await using var database = new TestDatabase();
        await database.InitializeAsync();
        await using var context = new TripsDbContext(
            TestDatabase.Configure<TripsDbContext>(database.DataSource, TripsRegistration.ConfigureDatabase));
        await context.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS btree_gist");
        await context.GetService<IMigrator>().MigrateAsync("20261209000000_InitialTrips");
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var driver = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await Insert(first, start, start.AddHours(1));
        await Insert(second, start.AddMinutes(30), start.AddHours(2));
        var conflict = await Assert.ThrowsAsync<PostgresException>(() => context.Database.MigrateAsync());
        Assert.Equal(PostgresErrorCodes.ExclusionViolation, conflict.SqlState);
        Assert.Contains(first.ToString(), conflict.MessageText);
        Assert.Contains(second.ToString(), conflict.MessageText);
        Assert.Equal(2L, await database.ScalarAsync<long>("SELECT count(*) FROM trips.trips WHERE state='Planned'"));

        await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE trips.trips SET state='Cancelled' WHERE id={second}");
        await context.Database.MigrateAsync();
        await Insert(Guid.NewGuid(), start.AddHours(1), start.AddHours(2));
        await Insert(Guid.NewGuid(), start.AddHours(3), start.AddHours(4));
        var overlap = await Assert.ThrowsAsync<PostgresException>(() => Insert(Guid.NewGuid(), start, start.AddMinutes(1)));
        Assert.Equal("ex_trips_driver_range", overlap.ConstraintName);
        Assert.Equal(3L, await database.ScalarAsync<long>("SELECT count(*) FROM trips.trips WHERE state='Planned'"));

        Task Insert(Guid id, DateTimeOffset departure, DateTimeOffset latestEnd) =>
            context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO trips.trips (id,driver_id,vehicle_id,version,state,departure,latest_end,
                    plan_version,has_commitments,snapshot)
                VALUES ({id},{driver},{Guid.NewGuid()},1,'Planned',{departure},{latestEnd},1,false,jsonb_build_object());
                INSERT INTO trips.route_plans (trip_id,version,geometry,snapshot)
                VALUES ({id},1,ST_GeomFromText('MULTILINESTRING((37 55, 38 55))',4326),jsonb_build_object());
                """);
    }
}
