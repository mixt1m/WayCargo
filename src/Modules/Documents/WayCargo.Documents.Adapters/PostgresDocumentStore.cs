using System.Collections.Immutable;

using Npgsql;

using NpgsqlTypes;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Documents.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Domain;

namespace WayCargo.Documents.Infrastructure;

internal sealed class DocumentTransaction(PostgresUnitOfWork unitOfWork, PostgresIdempotencyStore idempotency,
    PostgresOutbox outbox) : IDocumentTransaction
{
    public bool InTransaction => unitOfWork.CurrentTransaction is not null;

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, Func<T, bool> shouldCommit,
        CancellationToken ct) => unitOfWork.ExecuteAsync(work, shouldCommit, ct);

    public Task<DateTimeOffset> UtcNowAsync(CancellationToken ct) => unitOfWork.DatabaseNowAsync(ct);

    public async Task<DocumentReplay?> FindAsync(DocumentRequestKey key, CancellationToken ct) =>
        await idempotency.FindAsync<DocumentDetails>(Key(key), ct) is { } replay
            ? new(replay.RequestHash, replay.Response)
            : null;

    public async Task<DocumentReplay?> ReserveAsync(DocumentRequestKey key, CancellationToken ct) =>
        await idempotency.ReserveAsync<DocumentDetails>(Key(key), ct) is { } replay
            ? new(replay.RequestHash, replay.Response)
            : null;

    public Task CompleteAsync(DocumentRequestKey key, DocumentDetails response, CancellationToken ct) =>
        idempotency.CompleteAsync(Key(key), response, ct);

    public Task AppendAsync(IntegrationEvent<DocumentReviewed> message, CancellationToken ct) =>
        outbox.AppendAsync(message, ct);

    private static IdempotencyKey Key(DocumentRequestKey key) =>
        new(key.ActorId, key.Operation, key.Key, key.RequestHash);
}

internal sealed class PostgresDocumentStore(PostgresUnitOfWork unitOfWork) : IDocumentStore
{
    private const string Columns = """
        d.id, d.version, d.owner_id, d.subject_id, d.purpose, d.state, d.object_key, d.format, d.size_bytes, d.sha256,
        d.created_at, d.reviewer_id, d.reviewed_at, d.rejection_reason
        """;

    public async Task<DocumentRecord?> GetAsync(Guid id, ReadMode mode, CancellationToken ct)
    {
        if (mode == ReadMode.ForUpdate)
        {
            unitOfWork.RequireTransaction();
        }

        var rows = await ReadAsync($"SELECT {Columns} FROM documents.documents d WHERE d.id = $1" +
            (mode == ReadMode.ForUpdate ? " FOR UPDATE" : string.Empty), ct, P(id, NpgsqlDbType.Uuid));
        return rows.SingleOrDefault();
    }

    public async Task InsertAsync(DocumentRecord document, CancellationToken ct)
    {
        await using var command = Command("""
            INSERT INTO documents.documents (id, version, owner_id, subject_id, purpose, state, object_key, format,
                size_bytes, sha256, created_at, reviewer_id, reviewed_at, rejection_reason)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
            """);
        command.Parameters.Add(P(document.Id, NpgsqlDbType.Uuid));
        command.Parameters.Add(P(document.Version, NpgsqlDbType.Bigint));
        command.Parameters.Add(P(document.OwnerId, NpgsqlDbType.Uuid));
        command.Parameters.Add(P(document.SubjectId, NpgsqlDbType.Uuid));
        command.Parameters.Add(P(document.Purpose.ToString(), NpgsqlDbType.Text));
        command.Parameters.Add(P(document.State.ToString(), NpgsqlDbType.Text));
        command.Parameters.Add(P(document.ObjectKey, NpgsqlDbType.Varchar));
        command.Parameters.Add(P(document.Format.ToString(), NpgsqlDbType.Text));
        command.Parameters.Add(P(document.SizeBytes, NpgsqlDbType.Integer));
        command.Parameters.Add(P(document.Sha256, NpgsqlDbType.Char));
        command.Parameters.Add(P(document.CreatedAt, NpgsqlDbType.TimestampTz));
        command.Parameters.Add(P(document.ReviewerId, NpgsqlDbType.Uuid));
        command.Parameters.Add(P(document.ReviewedAt, NpgsqlDbType.TimestampTz));
        command.Parameters.Add(P(document.RejectionReason, NpgsqlDbType.Varchar));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateAsync(DocumentRecord document, long expectedVersion, CancellationToken ct)
    {
        await using var command = Command("""
            UPDATE documents.documents SET version = $3, state = $4, reviewer_id = $5, reviewed_at = $6,
                rejection_reason = $7
            WHERE id = $1 AND version = $2
            """);
        command.Parameters.Add(P(document.Id, NpgsqlDbType.Uuid));
        command.Parameters.Add(P(expectedVersion, NpgsqlDbType.Bigint));
        command.Parameters.Add(P(document.Version, NpgsqlDbType.Bigint));
        command.Parameters.Add(P(document.State.ToString(), NpgsqlDbType.Text));
        command.Parameters.Add(P(document.ReviewerId, NpgsqlDbType.Uuid));
        command.Parameters.Add(P(document.ReviewedAt, NpgsqlDbType.TimestampTz));
        command.Parameters.Add(P(document.RejectionReason, NpgsqlDbType.Varchar));
        if (await command.ExecuteNonQueryAsync(ct) != 1)
        {
            throw new ContractFailure(ErrorCodes.StaleVersion, document.Id);
        }
    }

    public async Task<Guid?> LockSubjectAsync(DocumentPurpose purpose, Guid subjectId, CancellationToken ct)
    {
        await using (var insert = Command("""
            INSERT INTO documents.subjects (purpose, subject_id, document_id, version) VALUES ($1, $2, NULL, 1)
            ON CONFLICT DO NOTHING
            """))
        {
            insert.Parameters.Add(P(purpose.ToString(), NpgsqlDbType.Text));
            insert.Parameters.Add(P(subjectId, NpgsqlDbType.Uuid));
            await insert.ExecuteNonQueryAsync(ct);
        }

        await using var select = Command("""
            SELECT document_id FROM documents.subjects WHERE purpose = $1 AND subject_id = $2 FOR UPDATE
            """);
        select.Parameters.Add(P(purpose.ToString(), NpgsqlDbType.Text));
        select.Parameters.Add(P(subjectId, NpgsqlDbType.Uuid));
        return await select.ExecuteScalarAsync(ct) as Guid?;
    }

    public async Task<Guid?> GetCurrentAsync(DocumentPurpose purpose, Guid subjectId, CancellationToken ct)
    {
        await using var select = unitOfWork.CreateCommand("""
            SELECT document_id FROM documents.subjects WHERE purpose = $1 AND subject_id = $2
            """);
        select.Parameters.Add(P(purpose.ToString(), NpgsqlDbType.Text));
        select.Parameters.Add(P(subjectId, NpgsqlDbType.Uuid));
        return await select.ExecuteScalarAsync(ct) as Guid?;
    }

    public async Task SetCurrentAsync(DocumentPurpose purpose, Guid subjectId, Guid documentId, CancellationToken ct)
    {
        await using var update = Command("""
            UPDATE documents.subjects SET document_id = $3, version = version + 1
            WHERE purpose = $1 AND subject_id = $2
            """);
        update.Parameters.Add(P(purpose.ToString(), NpgsqlDbType.Text));
        update.Parameters.Add(P(subjectId, NpgsqlDbType.Uuid));
        update.Parameters.Add(P(documentId, NpgsqlDbType.Uuid));
        if (await update.ExecuteNonQueryAsync(ct) != 1)
        {
            throw new InvalidOperationException("Lock the subject before replacing its document.");
        }
    }

    public async Task<ImmutableArray<(DocumentRecord Document, bool Current)>> ListByOwnerAsync(Guid ownerId,
        Guid? after, int limit, CancellationToken ct)
    {
        var result = ImmutableArray.CreateBuilder<(DocumentRecord, bool)>();
        await using var command = unitOfWork.CreateCommand($"""
            SELECT {Columns}, s.document_id IS NOT NULL OR d.purpose IN ('DeliveryEvidence','DisputeEvidence')
            FROM documents.documents d LEFT JOIN documents.subjects s ON s.document_id = d.id
            WHERE d.owner_id = $1 AND ($2::uuid IS NULL OR d.id < $2)
            ORDER BY d.id DESC LIMIT $3
            """);
        command.Parameters.Add(P(ownerId, NpgsqlDbType.Uuid));
        command.Parameters.Add(P(after, NpgsqlDbType.Uuid));
        command.Parameters.Add(P(limit, NpgsqlDbType.Integer));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add((Read(reader), reader.GetBoolean(14)));
        }

        return result.ToImmutable();
    }

    public Task<ImmutableArray<DocumentRecord>> ListForReviewAsync(Guid? after, int limit, CancellationToken ct) =>
        ReadAsync($"""
            SELECT {Columns} FROM documents.documents d JOIN documents.subjects s ON s.document_id = d.id
            WHERE d.state = 'Pending' AND ($1::uuid IS NULL OR d.id > $1)
            ORDER BY d.id LIMIT $2
            """, ct, P(after, NpgsqlDbType.Uuid), P(limit, NpgsqlDbType.Integer));

    public async Task AddIntentAsync(string objectKey, CancellationToken ct)
    {
        await using var command = Command("INSERT INTO documents.upload_intents (object_key) VALUES ($1)");
        command.Parameters.Add(P(objectKey, NpgsqlDbType.Varchar));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> LockIntentAsync(string objectKey, bool skipLocked, CancellationToken ct)
    {
        await using var command = Command("SELECT true FROM documents.upload_intents WHERE object_key = $1 FOR UPDATE" +
            (skipLocked ? " SKIP LOCKED" : string.Empty));
        command.Parameters.Add(P(objectKey, NpgsqlDbType.Varchar));
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task RemoveIntentAsync(string objectKey, CancellationToken ct)
    {
        await using var command = Command("DELETE FROM documents.upload_intents WHERE object_key = $1");
        command.Parameters.Add(P(objectKey, NpgsqlDbType.Varchar));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<ImmutableArray<string>> StaleIntentsAsync(TimeSpan age, int limit, CancellationToken ct)
    {
        await using var command = unitOfWork.CreateCommand("""
            SELECT object_key FROM documents.upload_intents WHERE created_at < clock_timestamp() - $1
            ORDER BY created_at, object_key LIMIT $2
            """);
        command.Parameters.Add(P(age, NpgsqlDbType.Interval));
        command.Parameters.Add(P(limit, NpgsqlDbType.Integer));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var keys = ImmutableArray.CreateBuilder<string>();
        while (await reader.ReadAsync(ct))
        {
            keys.Add(reader.GetString(0));
        }

        return keys.ToImmutable();
    }

    public async Task<bool> HasDocumentAsync(string objectKey, CancellationToken ct)
    {
        await using var command = unitOfWork.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM documents.documents WHERE object_key = $1)");
        command.Parameters.Add(P(objectKey, NpgsqlDbType.Varchar));
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private NpgsqlCommand Command(string sql)
    {
        unitOfWork.RequireTransaction();
        return unitOfWork.CreateCommand(sql);
    }

    private async Task<ImmutableArray<DocumentRecord>> ReadAsync(string sql, CancellationToken ct,
        params NpgsqlParameter[] parameters)
    {
        await using var command = unitOfWork.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = ImmutableArray.CreateBuilder<DocumentRecord>();
        while (await reader.ReadAsync(ct))
        {
            rows.Add(Read(reader));
        }

        return rows.ToImmutable();
    }

    private static DocumentRecord Read(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetInt64(1),
        reader.GetGuid(2), reader.GetGuid(3), Enum.Parse<DocumentPurpose>(reader.GetString(4)),
        Enum.Parse<DocumentState>(reader.GetString(5)), reader.GetString(6), Enum.Parse<FileFormat>(reader.GetString(7)),
        reader.GetInt32(8), reader.GetString(9), reader.GetFieldValue<DateTimeOffset>(10),
        reader.IsDBNull(11) ? null : reader.GetGuid(11),
        reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
        reader.IsDBNull(13) ? null : reader.GetString(13));

    private static NpgsqlParameter P(object? value, NpgsqlDbType type) =>
        new() { Value = value ?? DBNull.Value, NpgsqlDbType = type };
}
