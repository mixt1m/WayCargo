using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Reviews.Application;
using WayCargo.Reviews.Contracts.V1;

namespace WayCargo.Reviews.Infrastructure;

public sealed record OwnReview(int Rating, string? Comment, DateTimeOffset CreatedAt, bool Hidden);
public sealed record ReviewPage(IReadOnlyList<PublicReview> Items, string? NextCursor, long Count, decimal? Average);
public sealed record AdminReview(Guid Id, Guid OrderId, Guid DriverId, string? DriverName, int Rating, string? Comment,
    DateTimeOffset CreatedAt, long Version, bool Hidden, Guid AuthorId, string? AuthorName,
    Guid RecipientId, string? RecipientName, ReviewRecipientRole RecipientRole);
public sealed record AdminReviewPage(IReadOnlyList<AdminReview> Items, string? NextCursor);
public sealed record ReviewModerationResult(Guid Id, Guid OrderId, long Version, bool Hidden);

public sealed class ReviewStore(PostgresUnitOfWork unitOfWork) : IReviewWriter, IShipperReputationReader
{
    public async Task<ReviewReceipt> CreateAsync(Guid orderId, ReviewParties parties, int rating, string? comment,
        CancellationToken ct)
    {
        Guid id = Guid.CreateVersion7();
        await using var command = Command("""
            INSERT INTO reviews.reviews(id,order_id,author_id,recipient_id,recipient_role,rating,comment,created_at)
            VALUES ($1,$2,$3,$4,$5,$6,$7::text,clock_timestamp())
            ON CONFLICT ON CONSTRAINT uq_reviews_order_recipient_role DO NOTHING
            RETURNING version,created_at
            """, id, orderId, parties.AuthorId, parties.RecipientId, parties.RecipientRole.ToString(), rating,
            (object?)comment ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new ContractFailure(ErrorCodes.StateConflict);
        Guid driver = parties.RecipientRole == ReviewRecipientRole.Driver ? parties.RecipientId : parties.AuthorId;
        return new(id, driver, reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1))
        {
            RecipientId = parties.RecipientId,
            RecipientRole = parties.RecipientRole
        };
    }

    internal async Task<PublicReview?> GetAsync(Guid driver, Guid id, CancellationToken ct)
    {
        await using var command = Command("""
            SELECT id,rating,comment,created_at FROM reviews.reviews
            WHERE recipient_id=$1 AND id=$2 AND recipient_role='Driver' AND NOT hidden
            """, driver, id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader, 0) : null;
    }

    // Public reviews do not name their order, so the author reads the own one here, hidden or not.
    internal async Task<OwnReview?> GetOwnAsync(Guid order, ReviewParties parties, CancellationToken ct)
    {
        await using var command = Command("""
            SELECT rating,comment,created_at,hidden FROM reviews.reviews
            WHERE order_id=$1 AND recipient_role=$2 AND author_id=$3
            """, order, parties.RecipientRole.ToString(), parties.AuthorId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2), reader.GetBoolean(3))
            : null;
    }

    internal async Task<ReviewModerationResult> GetModerationAsync(Guid id, bool forUpdate, CancellationToken ct)
    {
        const string sql = "SELECT order_id,version,hidden FROM reviews.reviews WHERE id=$1";
        await using var command = Command(forUpdate ? sql + " FOR UPDATE" : sql, id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new ContractFailure(ErrorCodes.NotFound);
        return new(id, reader.GetGuid(0), reader.GetInt64(1), reader.GetBoolean(2));
    }

    internal async Task<ReviewModerationResult> ModerateAsync(Guid id, bool hidden, Action<long> checkVersion,
        CancellationToken ct)
    {
        unitOfWork.RequireTransaction();
        var current = await GetModerationAsync(id, true, ct);
        checkVersion(current.Version);
        if (current.Hidden == hidden) throw new ContractFailure(ErrorCodes.StateConflict);

        await using var command = Command("""
            UPDATE reviews.reviews SET hidden=$2,version=version+1 WHERE id=$1 RETURNING version
            """, id, hidden);
        long version = (long)(await command.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("The locked review disappeared."));
        return current with { Version = version, Hidden = hidden };
    }

    internal async Task<AdminReviewPage> ListForAdministrationAsync(int limit, TimestampCursor? after, CancellationToken ct)
    {
        const string select = """
            SELECT id,order_id,recipient_id,rating,comment,created_at,version,hidden,author_id,recipient_role
            FROM reviews.reviews
            """;
        const string tail = " ORDER BY created_at DESC,id DESC LIMIT $1";
        await using var command = after is null
            ? Command(select + tail, limit + 1)
            : Command(select + " WHERE (created_at,id) < ($2,$3)" + tail, limit + 1, after.At, after.Id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<AdminReview> items = [];
        while (await reader.ReadAsync(ct))
        {
            Guid recipient = reader.GetGuid(2);
            Guid author = reader.GetGuid(8);
            var role = Enum.Parse<ReviewRecipientRole>(reader.GetString(9));
            Guid driver = role == ReviewRecipientRole.Driver ? recipient : author;
            items.Add(new(reader.GetGuid(0), reader.GetGuid(1), driver, null, reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetInt64(6), reader.GetBoolean(7), author, null, recipient, null, role));
        }
        if (items.Count <= limit) return new(items, null);
        items.RemoveAt(limit);
        return new(items, new TimestampCursor(items[^1].CreatedAt, items[^1].Id).Encode());
    }

    private const string Visible = "FROM reviews.reviews WHERE recipient_id=$1 AND recipient_role=$2 AND NOT hidden";
    private const string Summary = "SELECT count(*) total,avg(rating) average " + Visible;

    public async Task<ReputationSummary> GetSummaryAsync(Guid shipperId, CancellationToken ct)
    {
        await using var command = Command(Summary, shipperId, nameof(ReviewRecipientRole.Shipper));
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return ReadSummary(reader);
    }

    public Task<ReputationPage> GetPageAsync(Guid shipperId, int limit, ReviewPosition? after, CancellationToken ct) =>
        ListAsync(shipperId, ReviewRecipientRole.Shipper, limit, after, ct);

    internal async Task<ReputationPage> ListAsync(Guid recipient, ReviewRecipientRole role, int limit,
        ReviewPosition? after, CancellationToken ct)
    {
        const string page = "SELECT id,rating,comment,created_at " + Visible;
        const string tail = " ORDER BY created_at DESC,id DESC LIMIT $3";
        string roleName = role.ToString();
        await using var command = after is null
            ? Command(page + tail, recipient, roleName, limit + 1)
            : Command(page + " AND (created_at,id) < ($4,$5)" + tail, recipient, roleName, limit + 1, after.CreatedAt, after.Id);
        command.CommandText = $"""
            SELECT summary.total,summary.average,page.*
            FROM ({Summary}) summary
            LEFT JOIN LATERAL ({command.CommandText}) page ON true
            ORDER BY page.created_at DESC,page.id DESC
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var summary = ReadSummary(reader);
        List<PublicReview> items = [];
        do
        {
            if (!reader.IsDBNull(2)) items.Add(Read(reader, 2));
        }
        while (await reader.ReadAsync(ct));
        if (items.Count <= limit) return new(items, null, summary);
        items.RemoveAt(limit);
        return new(items, new(items[^1].CreatedAt, items[^1].Id), summary);
    }

    private static ReputationSummary ReadSummary(NpgsqlDataReader reader) =>
        new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetDecimal(1));

    private static PublicReview Read(NpgsqlDataReader reader, int offset) => new(reader.GetGuid(offset),
        reader.GetInt32(offset + 1), reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2),
        reader.GetFieldValue<DateTimeOffset>(offset + 3));

    private NpgsqlCommand Command(string sql, params object[] parameters)
    {
        var command = unitOfWork.CreateCommand(sql);
        foreach (object value in parameters)
            command.Parameters.Add(value is DBNull
                ? new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = value }
                : new NpgsqlParameter { Value = value });
        return command;
    }
}
