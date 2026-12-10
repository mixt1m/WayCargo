using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace WayCargo.Identity.Infrastructure;

[DbContext(typeof(IdentityStoreContext))]
[Migration("20261211000400_AdministrativeUserIndex")]
public sealed class AdministrativeUserIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("CREATE INDEX ix_users_administration ON identity.users(created_at DESC,id DESC)");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP INDEX identity.ix_users_administration");
}
