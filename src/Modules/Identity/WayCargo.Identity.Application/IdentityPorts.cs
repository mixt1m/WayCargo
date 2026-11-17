using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;

namespace WayCargo.Identity.Application;

// The adapter binds the Identity store to the shared READ COMMITTED transaction.
// Mail, HTTP and other I/O never run inside ExecuteAsync.
public interface IIdentityTransaction
{
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, Func<T, bool> shouldCommit, CancellationToken ct);
    Task<DateTimeOffset> UtcNowAsync(CancellationToken ct);
    // Takes the row lock on identity.users inside the current transaction.
    Task<bool> LockUserAsync(Guid userId, CancellationToken ct);
    Task AppendAsync<TPayload>(IntegrationEvent<TPayload> message, CancellationToken ct)
        where TPayload : IIntegrationEventPayload;
}

public interface IRefreshSessionStore
{
    Task AddAsync(RefreshSession session, CancellationToken ct);
    // Locks the row; changes to the returned session are written by SaveAsync.
    Task<RefreshSession?> FindForUpdateAsync(string tokenHash, CancellationToken ct);
    Task SaveAsync(CancellationToken ct);
    Task<int> RevokeFamilyAsync(Guid familyId, DateTimeOffset now, string reason, CancellationToken ct);
    Task<int> RevokeUserAsync(Guid userId, DateTimeOffset now, string reason, CancellationToken ct);
}

public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);

public interface IAccessTokenIssuer
{
    AccessToken Issue(UserAccount user, IReadOnlyCollection<BusinessRole> roles, DateTimeOffset now);
}

public enum IdentityMailKind
{
    ConfirmEmail,
    AlreadyRegistered,
    ResetPassword
}

// Token is a one-time secret: adapters put it into the mail body only, never into logs.
public sealed record IdentityMail(IdentityMailKind Kind, string To, string DisplayName, Guid UserId, string? Token);

public interface IIdentityMailer
{
    Task SendAsync(IdentityMail mail, CancellationToken ct);
}

public sealed class IdentitySettings
{
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromDays(30);
    public string MfaIssuer { get; set; } = "WayCargo";

    public void Validate()
    {
        if (AccessTokenLifetime <= TimeSpan.Zero || AccessTokenLifetime > TimeSpan.FromHours(1) ||
            RefreshTokenLifetime <= AccessTokenLifetime || RefreshTokenLifetime > TimeSpan.FromDays(90) ||
            string.IsNullOrWhiteSpace(MfaIssuer))
        {
            throw new InvalidOperationException("Identity lifetimes are out of range.");
        }
    }
}

public sealed record AccountProfile(Guid Id, long Version, string Email, string DisplayName, string? Phone,
    ImmutableArray<BusinessRole> Roles, bool EmailConfirmed, bool MfaEnabled);

// RefreshToken goes only into the HttpOnly cookie, never into a JSON body.
public sealed record SignedIn(AccessToken Access, string RefreshToken, DateTimeOffset RefreshExpiresAt,
    AccountProfile Profile);

public sealed record AdministratorProvisioned(Guid UserId, string AuthenticatorKey, string AuthenticatorUri);
