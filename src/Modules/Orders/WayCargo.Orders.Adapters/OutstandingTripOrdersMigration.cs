using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace WayCargo.Orders.Infrastructure;

[DbContext(typeof(OrdersDbContext))]
[Migration("20261214000100_OutstandingTripOrders")]
public sealed class OutstandingTripOrdersMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE INDEX ix_orders_outstanding_trip ON orders.orders(trip_id)
            WHERE state IN ('Confirmed','Loaded','InTransit');
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP INDEX orders.ix_orders_outstanding_trip;");
}
