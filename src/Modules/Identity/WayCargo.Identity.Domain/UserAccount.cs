using System.Collections.Immutable;

using Microsoft.AspNetCore.Identity;

using WayCargo.Identity.Contracts.V1;

namespace WayCargo.Identity.Domain;

public enum AccountStatus
{
    Active,
    Suspended
}

// An individual's account. One account may hold both Shipper and Driver roles;
// administrators use a separate account with mandatory MFA.
public sealed class UserAccount : IdentityUser<Guid>
{
    public const int MaxDisplayNameLength = 100;
    public const int MaxPhoneLength = 32;
    public const int MaxReasonLength = 500;

    public string DisplayName { get; set; } = string.Empty;
    public AccountStatus Status { get; set; } = AccountStatus.Active;
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }
    public string? SuspensionReason { get; set; }

    public static UserAccount Create(string email, string displayName, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        UserName = email,
        Email = email,
        DisplayName = displayName,
        CreatedAt = now,
        Status = AccountStatus.Active
    };

    public bool IsActive => Status == AccountStatus.Active;

    public void Touch() => Version = checked(Version + 1);

    public void Suspend(string reason, DateTimeOffset now)
    {
        if (!IsActive)
        {
            throw new InvalidOperationException("The account is already suspended.");
        }

        Status = AccountStatus.Suspended;
        SuspendedAt = now;
        SuspensionReason = reason;
        Touch();
    }

    public ActorSnapshot ToSnapshot(IEnumerable<BusinessRole> roles) =>
        new(Id, Version, IsActive, EmailConfirmed, [.. roles.Order()]);
}

public static class AccountRules
{
    public static readonly ImmutableArray<BusinessRole> SelfServiceRoles = [BusinessRole.Shipper, BusinessRole.Driver];

    public static string RoleName(BusinessRole role) => role.ToString();

    // Self-service accounts choose Shipper, Driver or both. Administrator is provisioned separately.
    public static bool AreSelfServiceRoles(IReadOnlyCollection<BusinessRole>? roles) =>
        roles is { Count: > 0 } && roles.Distinct().Count() == roles.Count &&
        roles.All(SelfServiceRoles.Contains);

    public static bool IsDisplayName(string? value) =>
        value is not null && value.Trim().Length is > 0 and <= UserAccount.MaxDisplayNameLength &&
        !value.Any(char.IsControl);

    public static bool IsPhone(string? value) =>
        value is null || (value.Length is >= 5 and <= UserAccount.MaxPhoneLength &&
            value.All(character => char.IsAsciiDigit(character) || character is '+' or ' ' or '-' or '(' or ')'));

    public static bool IsReason(string? value) =>
        value is not null && value.Trim().Length is > 0 and <= UserAccount.MaxReasonLength;
}
