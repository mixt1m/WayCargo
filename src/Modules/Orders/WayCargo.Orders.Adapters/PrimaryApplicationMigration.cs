using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace WayCargo.Orders.Infrastructure;

[DbContext(typeof(OrdersDbContext))]
[Migration("20261213000200_PrimaryApplications")]
public sealed class PrimaryApplications : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE orders.transport_applications
          ALTER COLUMN trip_id DROP NOT NULL,
          ALTER COLUMN recommendation_id DROP NOT NULL,
          ALTER COLUMN submitted DROP NOT NULL,
          ADD COLUMN primary_calculation_id uuid,
          ADD COLUMN primary_submitted jsonb,
          ADD CONSTRAINT ck_application_source CHECK (
            (recommendation_id IS NOT NULL AND submitted IS NOT NULL AND trip_id IS NOT NULL
              AND primary_calculation_id IS NULL AND primary_submitted IS NULL)
            OR (recommendation_id IS NULL AND submitted IS NULL
              AND primary_calculation_id IS NOT NULL AND primary_submitted IS NOT NULL
              AND jsonb_typeof(primary_submitted) = 'object'
              AND ((state = 'Approved') = (trip_id IS NOT NULL)))
          );
        DROP INDEX orders.ux_pending_trip;
        CREATE UNIQUE INDEX ux_pending_trip ON orders.transport_applications(trip_id)
          WHERE state = 'Pending' AND trip_id IS NOT NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$
        BEGIN
          IF EXISTS (SELECT 1 FROM orders.transport_applications WHERE primary_calculation_id IS NOT NULL) THEN
            RAISE EXCEPTION 'Cannot remove primary application support while primary applications exist';
          END IF;
        END $$;
        DROP INDEX orders.ux_pending_trip;
        CREATE UNIQUE INDEX ux_pending_trip ON orders.transport_applications(trip_id) WHERE state = 'Pending';
        ALTER TABLE orders.transport_applications
          DROP CONSTRAINT ck_application_source,
          DROP COLUMN primary_calculation_id,
          DROP COLUMN primary_submitted,
          ALTER COLUMN trip_id SET NOT NULL,
          ALTER COLUMN recommendation_id SET NOT NULL,
          ALTER COLUMN submitted SET NOT NULL;
        """);
}
