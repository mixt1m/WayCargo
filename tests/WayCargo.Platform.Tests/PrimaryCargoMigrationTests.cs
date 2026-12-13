using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using WayCargo.Matching.Infrastructure;
using WayCargo.TestKit;

namespace WayCargo.Platform.Tests;

public sealed class PrimaryCargoMigrationTests
{
    [PostgresFact]
    public async Task UpgradeFromManualRecommendationsPreservesBothPreviousKinds()
    {
        await using var database = new TestDatabase();
        await database.InitializeAsync();
        await using var context = new MatchingDbContext(
            TestDatabase.Configure<MatchingDbContext>(database.DataSource, MatchingRegistration.ConfigureDatabase));
        await context.GetService<IMigrator>().MigrateAsync("20261213000100_ManualRecommendations");
        var job = Guid.CreateVersion7();
        var driver = Guid.CreateVersion7();
        var automatic = Guid.CreateVersion7();
        var manual = Guid.CreateVersion7();
        var cargo = Guid.CreateVersion7();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO matching.jobs(id, driver_id, trip_id, trip_version, vehicle_version)
            VALUES ({job}, {driver}, {Guid.CreateVersion7()}, 1, 1)
            """);
        await context.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO matching.recommendations(id, job_id, manual_driver_id, manual_key, cargo_id,
                cargo_version, valid_until, extra_seconds, extra_meters, snapshot, summary)
            VALUES ({{automatic}}, {{job}}, NULL, NULL, {{cargo}}, 1, now(), 0, 0,
                    jsonb_build_object('jobId', {{job}}), '{}'),
                   ({{manual}}, NULL, {{driver}}, 'manual', {{cargo}}, 1, now(), 0, 0,
                    jsonb_build_object('source', 'Manual'), '{}')
            """);

        await context.Database.MigrateAsync();

        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM matching.primary_cargo_calculations"));
        Assert.Equal(job.ToString(), await database.ScalarAsync<string>(
            "SELECT snapshot->>'jobId' FROM matching.recommendations WHERE id=$1 AND job_id=$2", automatic, job));
        Assert.Equal("Manual", await database.ScalarAsync<string>(
            "SELECT snapshot->>'source' FROM matching.recommendations WHERE id=$1 AND manual_driver_id=$2 AND manual_key='manual'",
            manual, driver));
    }
}
