using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace WayCargo.Trips.Infrastructure.Migrations;

[DbContext(typeof(TripsDbContext))]
[Migration("20261213000100_DriverAvailability")]
public sealed class DriverAvailability : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE trips.trips IN ACCESS EXCLUSIVE MODE;
        DO $$
        DECLARE conflicting record;
        BEGIN
          SELECT a.driver_id, a.id AS first_trip, b.id AS second_trip INTO conflicting
          FROM trips.trips a JOIN trips.trips b
            ON a.driver_id = b.driver_id AND a.id < b.id AND a.planned_range && b.planned_range
          WHERE a.state IN ('Planned','Active') AND b.state IN ('Planned','Active')
          ORDER BY a.id,b.id LIMIT 1;
          IF FOUND THEN
            RAISE EXCEPTION 'Overlapping Trips for driver %: % and %',
              conflicting.driver_id, conflicting.first_trip, conflicting.second_trip
              USING ERRCODE = '23P01';
          END IF;
        END $$;
        ALTER TABLE trips.trips ADD CONSTRAINT ex_trips_driver_range EXCLUDE USING gist
          (driver_id WITH =, planned_range WITH &&) WHERE (state IN ('Planned','Active'));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE trips.trips DROP CONSTRAINT ex_trips_driver_range;");
}
