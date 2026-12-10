using Npgsql;

using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.BuildingBlocks.Presentation;

namespace WayCargo.Notifications.Infrastructure;

public sealed record Notification(Guid Id, Guid ResourceId, string Type, DateTimeOffset OccurredAt,
    DateTimeOffset? ReadAt, long Version, string? Outcome = null);

public sealed record NotificationPage(IReadOnlyList<Notification> Items, string? NextCursor, long UnreadCount);

public sealed class NotificationStore(PostgresUnitOfWork unitOfWork)
{
    private const string Columns = "id,resource_id,type,occurred_at,read_at,version,outcome";

    internal async Task AddAsync(Guid eventId, Guid recipient, Guid resourceId, string type, DateTimeOffset at, string? outcome,
        CancellationToken ct)
    {
        await using var command = Command("""
            INSERT INTO notifications.notifications(id,event_id,recipient_id,resource_id,type,occurred_at,outcome)
            VALUES ($1,$2,$3,$4,$5,$6,$7) ON CONFLICT(event_id,recipient_id) DO NOTHING
            """, Guid.CreateVersion7(), eventId, recipient, resourceId, type, at.ToUniversalTime());
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text,
            Value = (object?)outcome ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(ct);
    }

    internal async Task<NotificationPage> ListAsync(Guid owner, int limit, TimestampCursor? after, CancellationToken ct)
    {
        // Both result sets share one PostgreSQL statement snapshot.
        const string page = $"SELECT {Columns} FROM notifications.notifications WHERE recipient_id=$1";
        const string tail = """
             ORDER BY occurred_at DESC,id DESC LIMIT $2
            """;
        await using var command = after is null
            ? Command(page + tail, owner, limit + 1)
            : Command(page + " AND (occurred_at,id) < ($3,$4)" + tail, owner, limit + 1, after.At, after.Id);
        command.CommandText = $"""
            SELECT (SELECT count(*) FROM notifications.notifications WHERE recipient_id=$1 AND read_at IS NULL),
                page.* FROM (SELECT 1) root LEFT JOIN LATERAL ({command.CommandText}) page ON true
            ORDER BY page.occurred_at DESC,page.id DESC
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<Notification> items = [];
        long unread = 0;
        while (await reader.ReadAsync(ct))
        {
            unread = reader.GetInt64(0);
            if (!reader.IsDBNull(1)) items.Add(Read(reader, 1));
        }
        if (items.Count <= limit) return new(items, null, unread);
        items.RemoveAt(limit);
        return new(items, new TimestampCursor(items[^1].OccurredAt, items[^1].Id).Encode(), unread);
    }

    internal async Task<Notification?> GetAsync(Guid owner, Guid id, CancellationToken ct)
    {
        await using var command = Command($"SELECT {Columns} FROM notifications.notifications WHERE recipient_id=$1 AND id=$2 FOR UPDATE",
            owner, id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader, 0) : null;
    }

    internal async Task<Notification> MarkAsync(Guid owner, Notification notification, CancellationToken ct)
    {
        await using var command = Command($"""
            UPDATE notifications.notifications SET read_at=clock_timestamp(),version=version+1
            WHERE recipient_id=$1 AND id=$2 RETURNING {Columns}
            """, owner, notification.Id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("The locked notification disappeared.");
        return Read(reader, 0);
    }

    private static Notification Read(NpgsqlDataReader reader, int offset) => new(reader.GetGuid(offset),
        reader.GetGuid(offset + 1), reader.GetString(offset + 2), reader.GetFieldValue<DateTimeOffset>(offset + 3),
        reader.IsDBNull(offset + 4) ? null : reader.GetFieldValue<DateTimeOffset>(offset + 4), reader.GetInt64(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6));

    private NpgsqlCommand Command(string sql, params object[] parameters)
    {
        var command = unitOfWork.CreateCommand(sql);
        foreach (object value in parameters) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
