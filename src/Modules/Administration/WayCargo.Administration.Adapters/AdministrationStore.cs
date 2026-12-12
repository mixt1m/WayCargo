using Npgsql;

using WayCargo.Administration.Application;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Administration.Infrastructure;

public sealed record AdministrativeAudit(Guid Id, Guid ActorId, string Operation, Guid ResourceId,
    string Reason, Guid CorrelationId, DateTimeOffset OccurredAt, string? ActorName = null, string? UserName = null);

public sealed record AdministrativePage<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed class AdministrationStore(PostgresUnitOfWork unitOfWork) : IDisputeStore
{
    private const string Columns = """
        id,order_id,driver_id,shipper_id,opened_by,opened_at,reason,evidence_ids,version,
        resolved_by,resolved_at,resolution
        """;

    public async Task<Dispute?> GetAsync(Guid id, bool forUpdate, CancellationToken ct)
    {
        if (forUpdate) unitOfWork.RequireTransaction();
        await using var command = Command($"SELECT {Columns} FROM administration.disputes WHERE id=$1", id);
        if (forUpdate) command.CommandText += " FOR UPDATE";
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<Dispute> OpenAsync(OrderAccessSnapshot order, Guid actor, string reason, Guid[] evidence,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var command = Command($"""
            INSERT INTO administration.disputes(id,order_id,driver_id,shipper_id,opened_by,opened_at,reason,evidence_ids,version)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8,1) ON CONFLICT(order_id) WHERE resolved_at IS NULL DO NOTHING
            RETURNING {Columns}
            """, Guid.CreateVersion7(), order.Id, order.DriverId, order.ShipperId, actor, now, reason, evidence);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new ContractFailure(ErrorCodes.StateConflict);
        return Read(reader);
    }

    public async Task<Dispute> ResolveAsync(Dispute dispute, Guid actor, string resolution, DateTimeOffset now,
        CancellationToken ct)
    {
        await using var command = Command($"""
            UPDATE administration.disputes SET version=version+1,resolved_by=$2,resolved_at=$3,resolution=$4
            WHERE id=$1 AND resolved_at IS NULL RETURNING {Columns}
            """, dispute.Id, actor, now, resolution);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new ContractFailure(ErrorCodes.StateConflict);
        return Read(reader);
    }

    internal async Task AuditAsync(Guid actor, string operation, Guid resource, string reason, Guid correlation,
        DateTimeOffset now, CancellationToken ct)
    {
        unitOfWork.RequireTransaction();
        await using var command = Command("""
            INSERT INTO administration.audit(id,actor_id,operation,resource_id,reason,correlation_id,occurred_at)
            VALUES ($1,$2,$3,$4,$5,$6,$7)
            """, Guid.CreateVersion7(), actor, operation, resource, reason, correlation, now);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal async Task<IReadOnlyList<Dispute>> ListForOrderAsync(Guid order, int limit, CancellationToken ct)
    {
        await using var command = Command($"""
            SELECT {Columns} FROM administration.disputes WHERE order_id=$1 ORDER BY opened_at DESC,id DESC LIMIT $2
            """, order, limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<Dispute> rows = [];
        while (await reader.ReadAsync(ct)) rows.Add(Read(reader));
        return rows;
    }

    internal Task<AdministrativePage<Dispute>> ListAsync(bool openOnly, int limit, TimestampCursor? after, CancellationToken ct) =>
        PageAsync($"SELECT {Columns} FROM administration.disputes WHERE {(openOnly ? "resolved_at IS NULL" : "true")}", "opened_at", Read,
            dispute => new(dispute.OpenedAt, dispute.Id), limit, after, ct);

    internal Task<AdministrativePage<AdministrativeAudit>> ListAuditAsync(int limit, TimestampCursor? after,
        CancellationToken ct) => PageAsync("""
            SELECT id,actor_id,operation,resource_id,reason,correlation_id,occurred_at FROM administration.audit WHERE true
            """, "occurred_at", reader => new AdministrativeAudit(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetGuid(3), reader.GetString(4), reader.GetGuid(5), reader.GetFieldValue<DateTimeOffset>(6)),
            audit => new(audit.OccurredAt, audit.Id), limit, after, ct);

    private async Task<AdministrativePage<T>> PageAsync<T>(string sql, string time, Func<NpgsqlDataReader,T> read,
        Func<T,TimestampCursor> cursor, int limit, TimestampCursor? after, CancellationToken ct)
    {
        string order = $" ORDER BY {time} DESC,id DESC LIMIT $1";
        await using var command = after is null
            ? Command(sql + order, limit + 1)
            : Command(sql + $" AND ({time},id) < ($2,$3)" + order, limit + 1, after.At, after.Id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<T> rows = [];
        while (await reader.ReadAsync(ct)) rows.Add(read(reader));
        if (rows.Count <= limit) return new(rows, null);
        rows.RemoveAt(limit);
        return new(rows, cursor(rows[^1]).Encode());
    }

    private static Dispute Read(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
        reader.GetGuid(3), reader.GetGuid(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetString(6),
        reader.GetFieldValue<Guid[]>(7), reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetGuid(9),
        reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
        reader.IsDBNull(11) ? null : reader.GetString(11));

    private NpgsqlCommand Command(string sql, params object[] parameters)
    {
        var command = unitOfWork.CreateCommand(sql);
        foreach (object value in parameters) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
