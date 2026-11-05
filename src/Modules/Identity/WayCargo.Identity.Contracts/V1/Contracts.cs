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
