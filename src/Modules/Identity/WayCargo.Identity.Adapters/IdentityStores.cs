using System.Collections.Immutable;
using System.Security.Claims;

using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;

namespace WayCargo.Identity.Infrastructure;

// Binds the scoped Identity context (used by UserManager) to the shared transaction.
internal sealed class IdentityTransaction(PostgresUnitOfWork unitOfWork, IdentityStoreContext db, PostgresOutbox outbox)
    : IIdentityTransaction
{
    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, Func<T, bool> shouldCommit,
        CancellationToken ct) =>
        unitOfWork.ExecuteAsync(async token =>
        {
            var transaction = unitOfWork.RequireTransaction();
            bool bound = db.Database.CurrentTransaction?.GetDbTransaction() == transaction;
            if (!bound)
            {
                db.Database.SetDbConnection(transaction.Connection);
                await db.Database.UseTransactionAsync(transaction, token);
            }

            try
            {
                return await work(token);
            }
            finally
            {
                if (!bound)
                {
                    await db.Database.UseTransactionAsync(null, CancellationToken.None);
                    // The shared connection returns to the pool; later reads open their own.
                    db.Database.SetDbConnection(null);
                    db.ChangeTracker.Clear();
                }
            }
        }, shouldCommit, ct);

    public Task<DateTimeOffset> UtcNowAsync(CancellationToken ct) => unitOfWork.DatabaseNowAsync(ct);

    public async Task<bool> LockUserAsync(Guid userId, CancellationToken ct)
    {
        unitOfWork.RequireTransaction();
        await using var command = unitOfWork.CreateCommand("SELECT 1 FROM identity.users WHERE id = $1 FOR UPDATE");
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    public Task AppendAsync<TPayload>(IntegrationEvent<TPayload> message, CancellationToken ct)
        where TPayload : IIntegrationEventPayload => outbox.AppendAsync(message, ct);
}

internal sealed class RefreshSessionStore(IdentityStoreContext db, PostgresUnitOfWork unitOfWork) : IRefreshSessionStore
{
    public async Task AddAsync(RefreshSession session, CancellationToken ct)
    {
        db.RefreshSessions.Add(session);
        await db.SaveChangesAsync(ct);
    }

    public async Task<RefreshSession?> FindForUpdateAsync(string tokenHash, CancellationToken ct)
    {
        unitOfWork.RequireTransaction();
        var rows = await db.RefreshSessions
            .FromSql($"SELECT * FROM identity.refresh_sessions WHERE token_hash = {tokenHash} FOR UPDATE")
            .ToListAsync(ct);
        return rows.SingleOrDefault();
    }

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public Task<int> RevokeFamilyAsync(Guid familyId, DateTimeOffset now, string reason, CancellationToken ct) =>
        db.RefreshSessions.Where(session => session.FamilyId == familyId && session.RevokedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(session => session.RevokedAt, now)
                .SetProperty(session => session.RevokedReason, reason), ct);

    public Task<int> RevokeUserAsync(Guid userId, DateTimeOffset now, string reason, CancellationToken ct) =>
        db.RefreshSessions.Where(session => session.UserId == userId && session.RevokedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(session => session.RevokedAt, now)
                .SetProperty(session => session.RevokedReason, reason), ct);
}

// Authoritative account state for other modules. ForUpdate locks the user row in the shared transaction.
internal sealed class PostgresActorReader(PostgresUnitOfWork unitOfWork) : IActorReader
{
    public async Task<ActorSnapshot?> GetAsync(Guid userId, ReadMode mode, CancellationToken ct)
    {
        if (mode == ReadMode.ForUpdate)
        {
            unitOfWork.RequireTransaction();
        }

        await using var command = unitOfWork.CreateCommand(mode == ReadMode.ForUpdate
            ? """
              SELECT u.version, u.status, u.email_confirmed, array(SELECT r.name FROM identity.user_roles ur
                JOIN identity.roles r ON r.id = ur.role_id WHERE ur.user_id = u.id)
              FROM identity.users u WHERE u.id = $1 FOR UPDATE OF u
              """
            : """
              SELECT u.version, u.status, u.email_confirmed, array(SELECT r.name FROM identity.user_roles ur
                JOIN identity.roles r ON r.id = ur.role_id WHERE ur.user_id = u.id)
              FROM identity.users u WHERE u.id = $1
              """);
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var roles = reader.GetFieldValue<string[]>(3)
            .Select(name => Enum.TryParse<BusinessRole>(name, out var role) ? role : (BusinessRole?)null)
            .OfType<BusinessRole>().Order().ToImmutableArray();
        return new(userId, reader.GetInt64(0), reader.GetString(1) == nameof(AccountStatus.Active),
            reader.GetBoolean(2), roles);
    }
}

internal sealed class PostgresPublicProfileReader(PostgresUnitOfWork unitOfWork) : IPublicProfileReader
{
    public async Task<PublicUserProfile?> GetAsync(Guid userId, CancellationToken ct)
    {
        await using var command = unitOfWork.CreateCommand("SELECT display_name FROM identity.users WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        return await command.ExecuteScalarAsync(ct) is string name && !string.IsNullOrWhiteSpace(name)
            ? new(name)
            : null;
    }
}

internal sealed class PostgresContactReader(PostgresUnitOfWork unitOfWork) : IContactReader
{
    public async Task<UserContact?> GetAsync(Guid userId, CancellationToken ct)
    {
        await using var command = unitOfWork.CreateCommand(
            "SELECT display_name, phone_number, email FROM identity.users WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetString(0), await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1), reader.GetString(2))
            : null;
    }
}

// UserId comes only from the validated bearer token, never from a request body.
internal sealed class HttpCurrentActor(IHttpContextAccessor accessor) : ICurrentActor
{
    public Guid? UserId => accessor.HttpContext?.User is { Identity.IsAuthenticated: true } user &&
        Guid.TryParse(user.FindFirstValue(IdentityClaims.Subject), out Guid id) && id != Guid.Empty
            ? id
            : null;
}

public static class IdentityClaims
{
    public const string Subject = "sub";
    public const string Role = "role";
}
