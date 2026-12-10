using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using Npgsql;

using WayCargo.Administration.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Documents.Infrastructure;
using WayCargo.Fleet.Infrastructure;
using WayCargo.Identity.Infrastructure;
using WayCargo.Matching.Infrastructure;
using WayCargo.Notifications.Infrastructure;
using WayCargo.Orders.Infrastructure;
using WayCargo.Reviews.Infrastructure;
using WayCargo.Tracking.Infrastructure;
using WayCargo.Trips.Infrastructure;

namespace WayCargo.Migrator;

internal sealed class PostgresMigrations(NpgsqlDataSource dataSource, ILogger<PostgresMigrations> logger)
{
    public async Task ApplyAsync(CancellationToken ct)
    {
        await using (var extensions = dataSource.CreateCommand(
            "CREATE EXTENSION IF NOT EXISTS postgis; CREATE EXTENSION IF NOT EXISTS btree_gist;"))
        {
            await extensions.ExecuteNonQueryAsync(ct);
        }

        await ApplyAsync<PlatformDbContext>(PlatformDbContext.Configure, options => new(options), ct);
        await ApplyAsync<IdentityStoreContext>(IdentityStoreContext.Configure, options => new(options), ct);
        await ApplyAsync<CargoDbContext>(CargoDbContext.Configure, options => new(options), ct);
        await ApplyAsync<DocumentsDbContext>(DocumentsDbContext.Configure, options => new(options), ct);
        await ApplyAsync<FleetDbContext>(FleetRegistration.ConfigureDatabase, options => new(options), ct);
        await ApplyAsync<TripsDbContext>(TripsRegistration.ConfigureDatabase, options => new(options), ct);
        await ApplyAsync<MatchingDbContext>(MatchingRegistration.ConfigureDatabase, options => new(options), ct);
        await ApplyAsync<OrdersDbContext>(OrdersDbContext.Configure, options => new(options), ct);
        await ApplyAsync<AdministrationDbContext>(AdministrationDbContext.Configure, options => new(options), ct);
        await ApplyAsync<NotificationsDbContext>(NotificationsDbContext.Configure, options => new(options), ct);
        await ApplyAsync<ReviewsDbContext>(ReviewsDbContext.Configure, options => new(options), ct);
        await ApplyAsync<TrackingDbContext>(TrackingRegistration.ConfigureDatabase, options => new(options), ct);
    }

    private async Task ApplyAsync<TContext>(Action<DbContextOptionsBuilder, NpgsqlDataSource> configure,
        Func<DbContextOptions<TContext>, TContext> create, CancellationToken ct) where TContext : DbContext
    {
        string context = typeof(TContext).Name;
        logger.LogInformation("Applying migrations for {Context}.", context);
        var options = new DbContextOptionsBuilder<TContext>();
        configure(options, dataSource);
        await using var db = create(options.Options);
        await db.Database.MigrateAsync(ct);
    }
}
