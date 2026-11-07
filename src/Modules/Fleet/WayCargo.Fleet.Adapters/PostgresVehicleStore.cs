using System.Collections.Immutable;
using System.Data;
using System.Data.Common;

using Microsoft.EntityFrameworkCore;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Fleet.Application;
using WayCargo.Fleet.Contracts.V1;

namespace WayCargo.Fleet.Infrastructure;

// Implemented by the host adapter over the same scope as IFleetCommandScope.
public interface IFleetPostgresScope
{
    DbTransaction? CurrentTransaction { get; }
}

internal sealed class PostgresVehicleStore(IDbContextFactory<FleetDbContext> contexts, IFleetPostgresScope scope)
    : IVehicleStore
{
    public async Task<VehicleSpecSnapshot?> GetAsync(Guid vehicleId, ReadMode mode, CancellationToken ct)
    {
        await using var db = await OpenAsync(mode == ReadMode.ForUpdate, ct);
        if (mode == ReadMode.Snapshot)
        {
            return (await db.Vehicles.AsNoTracking().SingleOrDefaultAsync(row => row.Id == vehicleId, ct))?.ToSnapshot();
        }

        var rows = await db.Vehicles.FromSql($"""
            SELECT * FROM fleet.vehicles WHERE id = {vehicleId} FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        return rows.SingleOrDefault()?.ToSnapshot();
    }

    public async Task<ImmutableArray<VehicleSpecSnapshot>> ListAsync(Guid ownerId, Guid? afterId, int limit,
        CancellationToken ct)
    {
        await using var db = await OpenAsync(false, ct);
        var query = afterId is { } cursor
            ? db.Vehicles.FromSql($"SELECT * FROM fleet.vehicles WHERE owner_id = {ownerId} AND id > {cursor}")
            : db.Vehicles.Where(row => row.OwnerId == ownerId);
        var page = await query.AsNoTracking().OrderBy(row => row.Id).Take(limit).ToListAsync(ct);
        return [.. page.Select(row => row.ToSnapshot())];
    }

    public async Task InsertAsync(VehicleSpecSnapshot snapshot, CancellationToken ct)
    {
        await using var db = await OpenAsync(true, ct);
        db.Vehicles.Add(VehicleRow.FromSnapshot(snapshot));
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(VehicleSpecSnapshot snapshot, long expectedVersion, CancellationToken ct)
    {
        await using var db = await OpenAsync(true, ct);
        var row = VehicleRow.FromSnapshot(snapshot);
        var entry = db.Vehicles.Update(row);
        entry.Property(value => value.OwnerId).IsModified = false;
        entry.Property(value => value.Active).OriginalValue = true;
        entry.Property(value => value.Version).OriginalValue = expectedVersion;
        await db.SaveChangesAsync(ct);
    }

    private async Task<FleetDbContext> OpenAsync(bool needsTransaction, CancellationToken ct)
    {
        var transaction = scope.CurrentTransaction;
        if (transaction is null && needsTransaction)
        {
            throw new InvalidOperationException("Fleet locking reads and writes require the shared transaction.");
        }

        var db = await contexts.CreateDbContextAsync(ct);
        try
        {
            if (transaction is not null)
            {
                if (transaction.Connection is not { } connection || transaction.IsolationLevel != IsolationLevel.ReadCommitted)
                {
                    throw new InvalidOperationException("Fleet requires an open READ COMMITTED transaction.");
                }

                db.Database.SetDbConnection(connection);
                await db.Database.UseTransactionAsync(transaction, ct);
            }

            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }
}
