using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Identity.Contracts.V1;

public enum BusinessRole
{
    Shipper,
    Driver,
    Administrator
}

public sealed record ActorSnapshot(Guid Id, long Version, bool Enabled, bool EmailConfirmed,
    ImmutableArray<BusinessRole> Roles);

public interface ICurrentActor
{ Guid? UserId { get; } }
public interface IActorReader
{
    Task<ActorSnapshot?> GetAsync(Guid userId, ReadMode mode, CancellationToken ct);
}

// The public name can be shown after the caller authorizes the surrounding resource.
public sealed record PublicUserProfile(string DisplayName);
public interface IPublicProfileReader
{
    Task<PublicUserProfile?> GetAsync(Guid userId, CancellationToken ct);
}

// Personal data: the caller must check that the viewer may see this user's contact.
public sealed record UserContact(string DisplayName, string? Phone, string? Email = null);
public interface IContactReader
{
    Task<UserContact?> GetAsync(Guid userId, CancellationToken ct);
}

// Existing contact fields for administrative order and dispute handling.
public sealed record AdministrativeContact(string DisplayName, string? Phone)
{
    public static AdministrativeContact? From(UserContact? contact) =>
        contact is null ? null : new(contact.DisplayName, contact.Phone);
}
