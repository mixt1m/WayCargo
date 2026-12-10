using System.Collections.Immutable;
using System.Globalization;
using System.Text.Encodings.Web;

using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;

namespace WayCargo.Identity.Application;

public sealed record RegisterAccount(string Email, string Password, string DisplayName,
    ImmutableArray<BusinessRole> Roles) : ICommand<Result>;
public sealed record VerifyEmail(Guid UserId, string Token) : ICommand<Result>;
public sealed record SignIn(string Email, string Password, string? MfaCode) : ICommand<Result<SignedIn>>;
public sealed record RefreshSignIn(string RefreshToken) : ICommand<Result<SignedIn>>;
public sealed record SignOut(string? RefreshToken) : ICommand<Result>;
public sealed record RequestPasswordReset(string Email) : ICommand<Result>;
public sealed record ResetPassword(Guid UserId, string Token, string NewPassword) : ICommand<Result>;

public sealed partial class AccountCommands(UserManager<UserAccount> users, IIdentityTransaction transaction,
    IRefreshSessionStore sessions, IAccessTokenIssuer tokens, IIdentityMailer mailer, IdentitySettings settings,
    ILogger<AccountCommands> logger) :
    ICommandHandler<RegisterAccount, Result>, ICommandHandler<VerifyEmail, Result>,
    ICommandHandler<SignIn, Result<SignedIn>>, ICommandHandler<RefreshSignIn, Result<SignedIn>>,
    ICommandHandler<SignOut, Result>, ICommandHandler<RequestPasswordReset, Result>,
    ICommandHandler<ResetPassword, Result>
{
    private static readonly Lazy<string> DummyHash = new(() =>
        new PasswordHasher<UserAccount>().HashPassword(new UserAccount(), Guid.NewGuid().ToString("N")));

    // Always accepted for a valid request, so the response does not reveal registered emails.
    public async Task<Result> HandleAsync(RegisterAccount command, CancellationToken ct)
    {
        var errors = new Dictionary<string, ImmutableArray<string>>();
        string email = command.Email?.Trim() ?? string.Empty;
        if (!IsEmail(email))
        {
            errors["email"] = ["Enter a valid email address."];
        }

        if (!AccountRules.IsDisplayName(command.DisplayName))
        {
            errors["displayName"] = ["Enter a name of up to 100 characters."];
        }

        if (command.Roles.IsDefault || !AccountRules.AreSelfServiceRoles(command.Roles))
        {
            errors["roles"] = ["Choose Shipper, Driver or both."];
        }

        var candidate = UserAccount.Create(email, command.DisplayName?.Trim() ?? string.Empty, DateTimeOffset.UnixEpoch);
        if (await ValidatePasswordAsync(candidate, command.Password) is { Length: > 0 } passwordErrors)
        {
            errors["password"] = passwordErrors;
        }

        if (errors.Count > 0)
        {
            return Result.Failure(Invalid(errors));
        }

        var mail = await transaction.ExecuteAsync(async token =>
        {
            var existing = await users.FindByEmailAsync(email);
            if (existing is not null)
            {
                // Re-registration resends confirmation to an unconfirmed owner and warns a confirmed one.
                return existing.EmailConfirmed
                    ? new IdentityMail(IdentityMailKind.AlreadyRegistered, existing.Email!, existing.DisplayName,
                        existing.Id, null)
                    : new IdentityMail(IdentityMailKind.ConfirmEmail, existing.Email!, existing.DisplayName,
                        existing.Id, await users.GenerateEmailConfirmationTokenAsync(existing));
            }

            var account = UserAccount.Create(email, command.DisplayName!.Trim(), await transaction.UtcNowAsync(token));
            Require(await users.CreateAsync(account, command.Password));
            Require(await users.AddToRolesAsync(account, command.Roles.Select(AccountRules.RoleName)));
            return new IdentityMail(IdentityMailKind.ConfirmEmail, email, account.DisplayName, account.Id,
                await users.GenerateEmailConfirmationTokenAsync(account));
        }, static _ => true, ct);

        await SendAsync(mail, ct);
        return Result.Success();
    }

    public Task<Result> HandleAsync(VerifyEmail command, CancellationToken ct) =>
        transaction.ExecuteAsync(async _ =>
        {
            var user = await users.FindByIdAsync(command.UserId.ToString());
            if (user is null || string.IsNullOrEmpty(command.Token))
            {
                return Result.Failure(InvalidToken());
            }

            if (user.EmailConfirmed)
            {
                return Result.Success();
            }

            user.Touch();
            var confirmed = await users.ConfirmEmailAsync(user, command.Token);
            return confirmed.Succeeded ? Result.Success() : Result.Failure(InvalidToken());
        }, static result => result.IsSuccess, ct);

    // Failed attempts must be committed so that lockout counts them.
    public Task<Result<SignedIn>> HandleAsync(SignIn command, CancellationToken ct) =>
        transaction.ExecuteAsync(async token =>
        {
            var user = string.IsNullOrWhiteSpace(command.Email) ? null : await users.FindByEmailAsync(command.Email.Trim());
            if (user is null)
            {
                users.PasswordHasher.VerifyHashedPassword(new UserAccount(), DummyHash.Value, command.Password ?? "");
                return Fail<SignedIn>(ErrorCodes.InvalidCredentials);
            }

            if (await users.IsLockedOutAsync(user))
            {
                return Fail<SignedIn>(ErrorCodes.QuotaExceeded);
            }

            if (!await users.CheckPasswordAsync(user, command.Password ?? ""))
            {
                await users.AccessFailedAsync(user);
                return Fail<SignedIn>(ErrorCodes.InvalidCredentials);
            }

            var roles = await RolesAsync(user);
            if (roles.Contains(BusinessRole.Administrator))
            {
                if (!user.TwoFactorEnabled)
                {
                    return Fail<SignedIn>(ErrorCodes.Forbidden);
                }

                if (string.IsNullOrWhiteSpace(command.MfaCode))
                {
                    return Fail<SignedIn>(ErrorCodes.MfaRequired);
                }

                if (!await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider,
                    command.MfaCode.Replace(" ", "", StringComparison.Ordinal)))
                {
                    await users.AccessFailedAsync(user);
                    return Fail<SignedIn>(ErrorCodes.InvalidCredentials);
                }
            }

            if (!user.EmailConfirmed)
            {
                return Fail<SignedIn>(ErrorCodes.EmailNotConfirmed);
            }

            if (!user.IsActive)
            {
                return Fail<SignedIn>(ErrorCodes.AccountSuspended);
            }

            await users.ResetAccessFailedCountAsync(user);
            var now = await transaction.UtcNowAsync(token);
            var (session, refresh) = RefreshSession.Start(user.Id, now, settings.RefreshTokenLifetime);
            await sessions.AddAsync(session, token);
            return Result<SignedIn>.Success(new(tokens.Issue(user, roles, now), refresh, session.ExpiresAt,
                Profile(user, roles)));
        }, static _ => true, ct);

    // Reuse detection is committed even though the caller receives 401.
    public Task<Result<SignedIn>> HandleAsync(RefreshSignIn command, CancellationToken ct) =>
        transaction.ExecuteAsync(async token =>
        {
            if (string.IsNullOrEmpty(command.RefreshToken) || command.RefreshToken.Length > 128)
            {
                return Fail<SignedIn>(ErrorCodes.Unauthorized);
            }

            var session = await sessions.FindForUpdateAsync(RefreshSession.Hash(command.RefreshToken), token);
            if (session is null)
            {
                return Fail<SignedIn>(ErrorCodes.Unauthorized);
            }

            var now = await transaction.UtcNowAsync(token);
            switch (session.Evaluate(now))
            {
                case RefreshOutcome.Reused:
                    LogReuse(logger, session.UserId, session.FamilyId);
                    await sessions.RevokeFamilyAsync(session.FamilyId, now, "reuse", token);
                    return Fail<SignedIn>(ErrorCodes.Unauthorized);
                case RefreshOutcome.Revoked or RefreshOutcome.Expired:
                    return Fail<SignedIn>(ErrorCodes.Unauthorized);
            }

            var user = await users.FindByIdAsync(session.UserId.ToString());
            if (user is not { EmailConfirmed: true } || !user.IsActive)
            {
                await sessions.RevokeFamilyAsync(session.FamilyId, now, "account", token);
                return Fail<SignedIn>(user?.IsActive == false ? ErrorCodes.AccountSuspended : ErrorCodes.Unauthorized);
            }

            var roles = await RolesAsync(user);
            if (roles.Contains(BusinessRole.Administrator) && !user.TwoFactorEnabled)
            {
                await sessions.RevokeFamilyAsync(session.FamilyId, now, "mfa-disabled", token);
                return Fail<SignedIn>(ErrorCodes.Forbidden);
            }

            var (next, refresh) = session.Rotate(now, settings.RefreshTokenLifetime);
            await sessions.SaveAsync(token);
            await sessions.AddAsync(next, token);
            return Result<SignedIn>.Success(new(tokens.Issue(user, roles, now), refresh, next.ExpiresAt,
                Profile(user, roles)));
        }, static _ => true, ct);

    public async Task<Result> HandleAsync(SignOut command, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(command.RefreshToken) || command.RefreshToken.Length > 128)
        {
            return Result.Success();
        }

        return await transaction.ExecuteAsync(async token =>
        {
            var session = await sessions.FindForUpdateAsync(RefreshSession.Hash(command.RefreshToken), token);
            if (session is not null)
            {
                await sessions.RevokeFamilyAsync(session.FamilyId, await transaction.UtcNowAsync(token), "logout", token);
            }

            return Result.Success();
        }, static _ => true, ct);
    }

    public async Task<Result> HandleAsync(RequestPasswordReset command, CancellationToken ct)
    {
        string email = command.Email?.Trim() ?? string.Empty;
        if (!IsEmail(email))
        {
            return Result.Failure(Invalid(new() { ["email"] = ["Enter a valid email address."] }));
        }

        var mail = await transaction.ExecuteAsync(async _ =>
        {
            var user = await users.FindByEmailAsync(email);
            return user is { EmailConfirmed: true } && user.IsActive
                ? new IdentityMail(IdentityMailKind.ResetPassword, user.Email!, user.DisplayName, user.Id,
                    await users.GeneratePasswordResetTokenAsync(user))
                : null;
        }, static _ => true, ct);

        if (mail is not null)
        {
            await SendAsync(mail, ct);
        }

        return Result.Success();
    }

    public Task<Result> HandleAsync(ResetPassword command, CancellationToken ct) =>
        transaction.ExecuteAsync(async token =>
        {
            var user = await users.FindByIdAsync(command.UserId.ToString());
            if (user is null || !user.IsActive || string.IsNullOrEmpty(command.Token))
            {
                return Result.Failure(InvalidToken());
            }

            if (await ValidatePasswordAsync(user, command.NewPassword) is { Length: > 0 } passwordErrors)
            {
                return Result.Failure(Invalid(new() { ["newPassword"] = passwordErrors }));
            }

            user.Touch();
            var reset = await users.ResetPasswordAsync(user, command.Token, command.NewPassword);
            if (!reset.Succeeded)
            {
                return Result.Failure(InvalidToken());
            }

            await sessions.RevokeUserAsync(user.Id, await transaction.UtcNowAsync(token), "password-reset", token);
            return Result.Success();
        }, static result => result.IsSuccess, ct);

    internal static AccountProfile Profile(UserAccount user, IReadOnlyCollection<BusinessRole> roles) =>
        new(user.Id, user.Version, user.Email!, user.DisplayName, user.PhoneNumber, [.. roles.Order()],
            user.EmailConfirmed, user.TwoFactorEnabled);

    private async Task<ImmutableArray<BusinessRole>> RolesAsync(UserAccount user) =>
        await IdentityRoles.ReadAsync(users, user);

    private async Task<ImmutableArray<string>> ValidatePasswordAsync(UserAccount user, string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length > 128)
        {
            return ["Enter a password of 10 to 128 characters."];
        }

        List<string> errors = [];
        foreach (var validator in users.PasswordValidators)
        {
            var result = await validator.ValidateAsync(users, user, password);
            errors.AddRange(result.Errors.Select(error => error.Description));
        }

        return [.. errors];
    }

    private async Task SendAsync(IdentityMail mail, CancellationToken ct)
    {
        try
        {
            await mailer.SendAsync(mail, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The token is not logged. The user can repeat registration or the reset request.
            LogMailFailed(logger, mail.Kind, mail.UserId, exception.GetType().Name);
        }
    }

    private static void Require(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Identity rejected a validated account: " +
                string.Join(", ", result.Errors.Select(error => error.Code)));
        }
    }

    private static bool IsEmail(string email) =>
        email.Length is > 2 and <= 254 && email.IndexOf('@', StringComparison.Ordinal) is > 0 and var at &&
        at < email.Length - 1 && email.IndexOf('@', at + 1) < 0 && !email.Any(char.IsWhiteSpace) &&
        !email.Any(char.IsControl);

    private static Error Invalid(Dictionary<string, ImmutableArray<string>> errors) =>
        new(ErrorCodes.InvalidInput, Errors: errors.ToImmutableDictionary());

    private static Error InvalidToken() =>
        new(ErrorCodes.InvalidInput, Errors: ImmutableDictionary<string, ImmutableArray<string>>.Empty
            .Add("token", ["The link is invalid or has expired."]));

    private static Result<T> Fail<T>(string code) => Result<T>.Failure(new(code));

    [LoggerMessage(LogLevel.Warning, "Refresh token reuse for user {UserId}; family {FamilyId} revoked.")]
    private static partial void LogReuse(ILogger logger, Guid userId, Guid familyId);

    [LoggerMessage(LogLevel.Warning, "Identity mail {Kind} for user {UserId} failed: {Error}.")]
    private static partial void LogMailFailed(ILogger logger, IdentityMailKind kind, Guid userId, string error);
}

internal static class IdentityRoles
{
    public static async Task<ImmutableArray<BusinessRole>> ReadAsync(UserManager<UserAccount> users, UserAccount user)
    {
        var names = await users.GetRolesAsync(user);
        return [.. names.Select(name => Enum.TryParse<BusinessRole>(name, out var role) ? role : (BusinessRole?)null)
            .OfType<BusinessRole>().Order()];
    }

    public static string AuthenticatorUri(string issuer, string email, string key) =>
        string.Create(CultureInfo.InvariantCulture,
            $"otpauth://totp/{UrlEncoder.Default.Encode(issuer)}:{UrlEncoder.Default.Encode(email)}?secret={key}&issuer={UrlEncoder.Default.Encode(issuer)}&digits=6");
}
