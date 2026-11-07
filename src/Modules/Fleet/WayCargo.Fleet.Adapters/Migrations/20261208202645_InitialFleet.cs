using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WayCargo.Fleet.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class InitialFleet : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "fleet");

            migrationBuilder.CreateTable(
                name: "vehicles",
                schema: "fleet",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    spec_version = table.Column<long>(type: "bigint", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    body_kind = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    max_payload_kg = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    max_gross_kg = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    tare_kg = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: true),
                    interior = table.Column<string>(type: "jsonb", nullable: true),
                    exterior = table.Column<string>(type: "jsonb", nullable: true),
                    door = table.Column<string>(type: "jsonb", nullable: true),
                    supports = table.Column<string>(type: "jsonb", nullable: false),
                    operating_range = table.Column<string>(type: "jsonb", nullable: true),
                    tags = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vehicles", x => x.id);
                    table.CheckConstraint("ck_vehicles_body_kind", "length(btrim(body_kind)) > 0");
                    table.CheckConstraint("ck_vehicles_door", "door IS NULL OR (interior IS NOT NULL AND COALESCE(\n    (door->>'leftMm')::bigint >= 0 AND (door->>'bottomMm')::bigint >= 0 AND\n    (door->>'widthMm')::bigint > 0 AND (door->>'heightMm')::bigint > 0 AND\n    (door->>'leftMm')::bigint + (door->>'widthMm')::bigint <= (interior->>'widthMm')::integer AND\n    (door->>'bottomMm')::bigint + (door->>'heightMm')::bigint <= (interior->>'heightMm')::integer,\n    false))");
                    table.CheckConstraint("ck_vehicles_exterior", "exterior IS NULL OR COALESCE(\n    (exterior->>'lengthMm')::integer > 0 AND\n    (exterior->>'widthMm')::integer > 0 AND\n    (exterior->>'heightMm')::integer > 0, false)");
                    table.CheckConstraint("ck_vehicles_interior", "interior IS NULL OR COALESCE(\n    (interior->>'lengthMm')::integer > 0 AND\n    (interior->>'widthMm')::integer > 0 AND\n    (interior->>'heightMm')::integer > 0, false)");
                    table.CheckConstraint("ck_vehicles_mass", "max_payload_kg > 0 AND max_gross_kg >= max_payload_kg AND (tare_kg IS NULL OR (tare_kg > 0 AND tare_kg + max_payload_kg <= max_gross_kg))");
                    table.CheckConstraint("ck_vehicles_operating_range", "operating_range IS NULL OR COALESCE((operating_range->>'minCelsius')::numeric <= (operating_range->>'maxCelsius')::numeric, false)");
                    table.CheckConstraint("ck_vehicles_spec_version", "spec_version > 0");
                    table.CheckConstraint("ck_vehicles_supports", "jsonb_array_length(supports) <= 16");
                    table.CheckConstraint("ck_vehicles_tags", "jsonb_array_length(tags) <= 32");
                });

            migrationBuilder.CreateIndex(
                name: "ix_vehicles_owner_id_id",
                schema: "fleet",
                table: "vehicles",
                columns: new[] { "owner_id", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "vehicles",
                schema: "fleet");
        }
    }
}
