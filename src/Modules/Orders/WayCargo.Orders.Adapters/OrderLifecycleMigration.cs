using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace WayCargo.Orders.Infrastructure;

[DbContext(typeof(OrdersDbContext))]
[Migration("20261210000200_OrderLifecycle")]
public sealed class OrderLifecycleMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE orders.order_history ALTER COLUMN actor_id DROP NOT NULL;
        ALTER TABLE orders.orders ADD COLUMN auto_close_at timestamptz;
        ALTER TABLE orders.orders ADD COLUMN has_open_dispute boolean NOT NULL DEFAULT false;
        UPDATE orders.orders SET auto_close_at = (snapshot->>'deliveredAt')::timestamptz + interval '72 hours',
            has_open_dispute = COALESCE((snapshot->>'hasOpenDispute')::boolean,false)
            WHERE state = 'Delivered';
        ALTER TABLE orders.orders ADD CONSTRAINT ck_order_close_deadline
            CHECK (state <> 'Delivered' OR auto_close_at IS NOT NULL);
        CREATE INDEX ix_orders_auto_close ON orders.orders(auto_close_at,id)
            WHERE state='Delivered' AND NOT has_open_dispute;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP INDEX orders.ix_orders_auto_close;
        ALTER TABLE orders.orders DROP CONSTRAINT ck_order_close_deadline,
            DROP COLUMN has_open_dispute, DROP COLUMN auto_close_at;
        -- PostgreSQL refuses this downgrade if system-authored history exists.
        ALTER TABLE orders.order_history ALTER COLUMN actor_id SET NOT NULL;
        """);
}
