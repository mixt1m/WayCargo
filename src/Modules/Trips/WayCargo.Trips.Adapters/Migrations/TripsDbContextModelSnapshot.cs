using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace WayCargo.Trips.Infrastructure.Migrations;

[DbContext(typeof(TripsDbContext))]
public sealed class TripsDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder
            .HasAnnotation("ProductVersion", "10.0.15")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.UseIdentityByDefaultColumns();
        modelBuilder.Entity("WayCargo.Trips.Infrastructure.TripRow", row =>
        {
            row.Property<Guid>("Id").HasColumnName("id").HasColumnType("uuid");
            row.Property<Guid>("DriverId").HasColumnName("driver_id").HasColumnType("uuid");
            row.Property<Guid>("VehicleId").HasColumnName("vehicle_id").HasColumnType("uuid");
            row.Property<long>("Version").HasColumnName("version").HasColumnType("bigint").IsConcurrencyToken();
            row.Property<string>("State").HasColumnName("state").HasColumnType("text").IsRequired().IsConcurrencyToken();
            row.Property<DateTimeOffset>("Departure").HasColumnName("departure").HasColumnType("timestamp with time zone");
            row.Property<DateTimeOffset>("LatestEnd").HasColumnName("latest_end").HasColumnType("timestamp with time zone");
            row.Property<long?>("PlanVersion").HasColumnName("plan_version").HasColumnType("bigint");
            row.Property<bool>("HasCommitments").HasColumnName("has_commitments").HasColumnType("boolean");
            row.Property<string>("Snapshot").HasColumnName("snapshot").HasColumnType("jsonb").IsRequired();
            row.HasKey("Id");
            row.ToTable("trips", "trips");
        });
    }
}
