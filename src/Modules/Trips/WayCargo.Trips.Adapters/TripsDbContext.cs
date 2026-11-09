using Microsoft.EntityFrameworkCore;

namespace WayCargo.Trips.Infrastructure;

public sealed class TripsDbContext(DbContextOptions<TripsDbContext> options) : DbContext(options)
{
    internal DbSet<TripRow> Trips => Set<TripRow>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        var row = builder.Entity<TripRow>();
        row.ToTable("trips", "trips");
        row.HasKey(value => value.Id);
        row.Property(value => value.Id).HasColumnName("id").ValueGeneratedNever();
        row.Property(value => value.DriverId).HasColumnName("driver_id");
        row.Property(value => value.VehicleId).HasColumnName("vehicle_id");
        row.Property(value => value.Version).HasColumnName("version").IsConcurrencyToken();
        row.Property(value => value.State).HasColumnName("state").IsConcurrencyToken();
        row.Property(value => value.Departure).HasColumnName("departure");
        row.Property(value => value.LatestEnd).HasColumnName("latest_end");
        row.Property(value => value.PlanVersion).HasColumnName("plan_version");
        row.Property(value => value.HasCommitments).HasColumnName("has_commitments");
        row.Property(value => value.Snapshot).HasColumnName("snapshot").HasColumnType("jsonb").IsRequired();
    }
}

internal sealed class TripRow
{
    public Guid Id { get; set; }
    public Guid DriverId { get; set; }
    public Guid VehicleId { get; set; }
    public long Version { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset Departure { get; set; }
    public DateTimeOffset LatestEnd { get; set; }
    public long? PlanVersion { get; set; }
    public bool HasCommitments { get; set; }
    public string Snapshot { get; set; } = "";
}
