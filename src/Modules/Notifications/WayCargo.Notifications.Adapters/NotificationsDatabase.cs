using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

namespace WayCargo.Notifications.Infrastructure;

public sealed class NotificationsDbContext(DbContextOptions<NotificationsDbContext> options) : DbContext(options)
{
    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "notifications"));
}

[DbContext(typeof(NotificationsDbContext))]
[Migration("20261211000100_InitialNotifications")]
public sealed class InitialNotifications : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE notifications.notifications (
            id uuid PRIMARY KEY,
            event_id uuid NOT NULL,
            recipient_id uuid NOT NULL,
            resource_id uuid NOT NULL,
            type text NOT NULL,
            occurred_at timestamptz NOT NULL,
            outcome varchar(32),
            read_at timestamptz,
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            UNIQUE(event_id,recipient_id)
        );
        CREATE INDEX ix_notifications_recipient ON notifications.notifications(recipient_id,occurred_at DESC,id DESC);
        CREATE INDEX ix_notifications_unread ON notifications.notifications(recipient_id) WHERE read_at IS NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE notifications.notifications");
}
