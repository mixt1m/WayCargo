using System.Collections.Immutable;

using Microsoft.AspNetCore.Identity;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;

namespace WayCargo.Identity.Application;

// Absent members keep their value. Phone may be cleared with an explicit null.
public sealed record ProfilePatch(string? DisplayName, bool PhoneSpecified, string? Phone,
    ImmutableArray<BusinessRole>? Roles);

public sealed record GetMyProfile : IQuery<Result<AccountProfile>>;
public sealed record UpdateMyProfile(Func<long, Error?> CheckVersion, ProfilePatch Patch)
    : ICommand<Result<AccountProfile>>;

public sealed class ProfileCommands(ICurrentActor currentActor, UserManager<UserAccount> users,
    IIdentityTransaction transaction) : IQueryHandler<GetMyProfile, Result<AccountProfile>>,
    ICommandHandler<UpdateMyProfile, Result<AccountProfile>>
{
    public async Task<Result<AccountProfile>> HandleAsync(GetMyProfile query, CancellationToken ct)
    {
        if (currentActor.UserId is not { } id)
        {
            return Result<AccountProfile>.Failure(new(ErrorCodes.Unauthorized));
        }

        var user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Result<AccountProfile>.Failure(new(ErrorCodes.Unauthorized));
        }

        if (!user.IsActive)
        {
            return Result<AccountProfile>.Failure(new(ErrorCodes.AccountSuspended));
        }

        return Result<AccountProfile>.Success(AccountCommands.Profile(user, await IdentityRoles.ReadAsync(users, user)));
    }

    public Task<Result<AccountProfile>> HandleAsync(UpdateMyProfile command, CancellationToken ct)
    {
        if (currentActor.UserId is not { } id)
        {
            return Task.FromResult(Result<AccountProfile>.Failure(new(ErrorCodes.Unauthorized)));
        }

        var patch = command.Patch;
        var errors = new Dictionary<string, ImmutableArray<string>>();
        if (patch.DisplayName is not null && !AccountRules.IsDisplayName(patch.DisplayName))
        {
            errors["displayName"] = ["Enter a name of up to 100 characters."];
        }

        if (patch.PhoneSpecified && !AccountRules.IsPhone(patch.Phone))
        {
            errors["phone"] = ["Enter a phone number of 5 to 32 digits and separators."];
        }

        if (patch.Roles is { } requested && (requested.IsDefault || !AccountRules.AreSelfServiceRoles(requested)))
        {
            errors["roles"] = ["Choose Shipper, Driver or both."];
        }

        if (errors.Count > 0)
        {
            return Task.FromResult(Result<AccountProfile>.Failure(
                new(ErrorCodes.InvalidInput, Errors: errors.ToImmutableDictionary())));
        }

        return transaction.ExecuteAsync(async token =>
        {
            if (!await transaction.LockUserAsync(id, token) || await users.FindByIdAsync(id.ToString()) is not { } user)
            {
                return Result<AccountProfile>.Failure(new(ErrorCodes.Unauthorized));
            }

            if (!user.IsActive)
            {
                return Result<AccountProfile>.Failure(new(ErrorCodes.AccountSuspended));
            }

            if (command.CheckVersion(user.Version) is { } precondition)
            {
                return Result<AccountProfile>.Failure(precondition);
            }

            var roles = await IdentityRoles.ReadAsync(users, user);
            bool changed = false;
            if (patch.DisplayName is { } name && name.Trim() != user.DisplayName)
            {
                user.DisplayName = name.Trim();
                changed = true;
            }

            if (patch.PhoneSpecified && patch.Phone != user.PhoneNumber)
            {
                user.PhoneNumber = patch.Phone;
                changed = true;
            }

            if (patch.Roles is { } next && !next.Order().SequenceEqual(roles))
            {
                if (roles.Contains(BusinessRole.Administrator))
                {
                    return Result<AccountProfile>.Failure(new(ErrorCodes.Forbidden));
                }

                Require(await users.RemoveFromRolesAsync(user, roles.Except(next).Select(AccountRules.RoleName)));
                Require(await users.AddToRolesAsync(user, next.Except(roles).Select(AccountRules.RoleName)));
                roles = [.. next.Order()];
                changed = true;
            }

            if (changed)
            {
                user.Touch();
                Require(await users.UpdateAsync(user));
            }

            return Result<AccountProfile>.Success(AccountCommands.Profile(user, roles));
        }, static result => result.IsSuccess, ct);
    }

    private static void Require(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Identity rejected the profile change: " +
                string.Join(", ", result.Errors.Select(error => error.Code)));
        }
    }
}

// Internal services for Administration (A06) and the Migrator seed. Callers authorize first.
public sealed class AccountAdministration(UserManager<UserAccount> users, IIdentityTransaction transaction,
    IRefreshSessionStore sessions, IdentitySettings settings)
{
    // Revokes sessions and publishes user.suspended.v1 in the same transaction.
    public Task<Result<ActorSnapshot>> SuspendAsync(Guid userId, string reason, Guid correlationId, CancellationToken ct)
    {
        if (!AccountRules.IsReason(reason))
        {
            return Task.FromResult(Result<ActorSnapshot>.Failure(new(ErrorCodes.InvalidInput, userId)));
        }

        return transaction.ExecuteAsync(async token =>
        {
            if (!await transaction.LockUserAsync(userId, token) ||
                await users.FindByIdAsync(userId.ToString()) is not { } user)
            {
                return Result<ActorSnapshot>.Failure(new(ErrorCodes.NotFound, userId));
            }

            var roles = await IdentityRoles.ReadAsync(users, user);
            if (!user.IsActive)
            {
                return Result<ActorSnapshot>.Success(user.ToSnapshot(roles));
            }

            var now = await transaction.UtcNowAsync(token);
            user.Suspend(reason.Trim(), now);
            Require(await users.UpdateAsync(user));
            Require(await users.UpdateSecurityStampAsync(user));
            await sessions.RevokeUserAsync(user.Id, now, "suspended", token);
            await transaction.AppendAsync(new IntegrationEvent<UserSuspended>(Guid.CreateVersion7(),
                IdentityEventTypes.Suspended, IntegrationEvent<UserSuspended>.CurrentSchemaVersion, user.Id,
                user.Version, now, correlationId, correlationId, new(user.Id)), token);
            return Result<ActorSnapshot>.Success(user.ToSnapshot(roles));
        }, static result => result.IsSuccess, ct);
    }

    // Creates the separate administrator account with a confirmed email and TOTP enabled.
    // The authenticator key is returned once for the operator; it is never logged.
    public Task<Result<AdministratorProvisioned>> ProvisionAdministratorAsync(string email, string password,
        string displayName, CancellationToken ct) =>
        transaction.ExecuteAsync(async token =>
        {
            if (await users.FindByEmailAsync(email.Trim()) is not null)
            {
                return Result<AdministratorProvisioned>.Failure(new(ErrorCodes.StateConflict));
            }

            var admin = UserAccount.Create(email.Trim(), displayName.Trim(), await transaction.UtcNowAsync(token));
            admin.EmailConfirmed = true;
            var created = await users.CreateAsync(admin, password);
            if (!created.Succeeded)
            {
                return Result<AdministratorProvisioned>.Failure(new(ErrorCodes.InvalidInput, Errors:
                    ImmutableDictionary<string, ImmutableArray<string>>.Empty.Add("password",
                        [.. created.Errors.Select(error => error.Description)])));
            }

            Require(await users.AddToRoleAsync(admin, AccountRules.RoleName(BusinessRole.Administrator)));
            Require(await users.ResetAuthenticatorKeyAsync(admin));
            Require(await users.SetTwoFactorEnabledAsync(admin, true));
            string key = await users.GetAuthenticatorKeyAsync(admin) ??
                throw new InvalidOperationException("The authenticator key was not stored.");
            return Result<AdministratorProvisioned>.Success(new(admin.Id, key,
                IdentityRoles.AuthenticatorUri(settings.MfaIssuer, admin.Email!, key)));
        }, static result => result.IsSuccess, ct);

    private static void Require(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Identity rejected an administrative change: " +
                string.Join(", ", result.Errors.Select(error => error.Code)));
        }
    }
}
