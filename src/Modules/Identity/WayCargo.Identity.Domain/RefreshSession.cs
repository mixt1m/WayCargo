using System.Security.Cryptography;
using System.Text;

namespace WayCargo.Identity.Domain;

public enum RefreshOutcome
{
    Valid,
    // A rotated token was presented again: treat the family as stolen.
    Reused,
    Revoked,
    Expired
}

// One refresh token. Only its SHA-256 hash is stored. Rotation keeps the family,
// so presenting any already rotated token revokes every token of that login.
public sealed class RefreshSession
{
    private RefreshSession()
    {
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public Guid FamilyId { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? RotatedAt { get; private set; }
    public Guid? ReplacedBy { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public string? RevokedReason { get; private set; }

    public static (RefreshSession Session, string Token) Start(Guid userId, DateTimeOffset now, TimeSpan lifetime) =>
        Issue(userId, Guid.CreateVersion7(), now, lifetime);

    public RefreshOutcome Evaluate(DateTimeOffset now) => this switch
    {
        { RotatedAt: not null } => RefreshOutcome.Reused,
        { RevokedAt: not null } => RefreshOutcome.Revoked,
        _ when now >= ExpiresAt => RefreshOutcome.Expired,
        _ => RefreshOutcome.Valid
    };

    public (RefreshSession Session, string Token) Rotate(DateTimeOffset now, TimeSpan lifetime)
    {
        if (Evaluate(now) != RefreshOutcome.Valid)
        {
            throw new InvalidOperationException("Only a valid refresh token can be rotated.");
        }

        var next = Issue(UserId, FamilyId, now, lifetime);
        RotatedAt = now;
        ReplacedBy = next.Session.Id;
        return next;
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static (RefreshSession Session, string Token) Issue(Guid userId, Guid familyId, DateTimeOffset now,
        TimeSpan lifetime)
    {
        string token = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (new RefreshSession
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            FamilyId = familyId,
            TokenHash = Hash(token),
            CreatedAt = now,
            ExpiresAt = now + lifetime
        }, token);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
