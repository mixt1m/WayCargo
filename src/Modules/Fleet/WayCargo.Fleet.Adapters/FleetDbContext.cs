using Microsoft.EntityFrameworkCore;

namespace WayCargo.Fleet.Infrastructure;

public sealed class FleetDbContext(DbContextOptions<FleetDbContext> options) : DbContext(options)
{
    internal DbSet<VehicleRow> Vehicles => Set<VehicleRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        ConfigureVehicles(modelBuilder);

    internal static void ConfigureVehicles(ModelBuilder modelBuilder)
    {
        var row = modelBuilder.Entity<VehicleRow>();
        row.ToTable("vehicles", "fleet", table =>
        {
            table.HasCheckConstraint("ck_vehicles_spec_version", "spec_version > 0");
            table.HasCheckConstraint("ck_vehicles_body_kind", "length(btrim(body_kind)) > 0");
            table.HasCheckConstraint("ck_vehicles_mass",
                "max_payload_kg > 0 AND max_gross_kg >= max_payload_kg AND " +
                "(tare_kg IS NULL OR (tare_kg > 0 AND tare_kg + max_payload_kg <= max_gross_kg))");
            table.HasCheckConstraint("ck_vehicles_interior", SizeCheck("interior"));
            table.HasCheckConstraint("ck_vehicles_exterior", SizeCheck("exterior"));
            table.HasCheckConstraint("ck_vehicles_door", """
                door IS NULL OR (interior IS NOT NULL AND COALESCE(
                    (door->>'leftMm')::bigint >= 0 AND (door->>'bottomMm')::bigint >= 0 AND
                    (door->>'widthMm')::bigint > 0 AND (door->>'heightMm')::bigint > 0 AND
                    (door->>'leftMm')::bigint + (door->>'widthMm')::bigint <= (interior->>'widthMm')::integer AND
                    (door->>'bottomMm')::bigint + (door->>'heightMm')::bigint <= (interior->>'heightMm')::integer,
                    false))
                """);
            table.HasCheckConstraint("ck_vehicles_supports", "jsonb_array_length(supports) <= 16");
            table.HasCheckConstraint("ck_vehicles_tags", "jsonb_array_length(tags) <= 32");
            table.HasCheckConstraint("ck_vehicles_operating_range",
                "operating_range IS NULL OR COALESCE((operating_range->>'minCelsius')::numeric <= " +
                "(operating_range->>'maxCelsius')::numeric, false)");
        });
        row.HasKey(value => value.Id).HasName("pk_vehicles");
        row.HasIndex(value => new { value.OwnerId, value.Id }, "ix_vehicles_owner_id_id");
        row.Property(value => value.Id).HasColumnName("id").ValueGeneratedNever();
        row.Property(value => value.OwnerId).HasColumnName("owner_id").IsConcurrencyToken();
        row.Property(value => value.Version).HasColumnName("spec_version").IsConcurrencyToken();
        row.Property(value => value.Active).HasColumnName("active").IsConcurrencyToken();
        row.Property(value => value.BodyKind).HasColumnName("body_kind").HasMaxLength(100);
        row.Property(value => value.MaxPayloadKg).HasColumnName("max_payload_kg").HasPrecision(18, 3);
        row.Property(value => value.MaxGrossKg).HasColumnName("max_gross_kg").HasPrecision(18, 3);
        row.Property(value => value.TareKg).HasColumnName("tare_kg").HasPrecision(18, 3);
        row.Property(value => value.Interior).HasColumnName("interior").HasColumnType("jsonb");
        row.Property(value => value.Exterior).HasColumnName("exterior").HasColumnType("jsonb");
        row.Property(value => value.Door).HasColumnName("door").HasColumnType("jsonb");
        row.Property(value => value.Supports).HasColumnName("supports").HasColumnType("jsonb");
        row.Property(value => value.OperatingRange).HasColumnName("operating_range").HasColumnType("jsonb");
        row.Property(value => value.Tags).HasColumnName("tags").HasColumnType("jsonb");
    }

    private static string SizeCheck(string column) => $"""
        {column} IS NULL OR COALESCE(
            ({column}->>'lengthMm')::integer > 0 AND
            ({column}->>'widthMm')::integer > 0 AND
            ({column}->>'heightMm')::integer > 0, false)
        """;
}
