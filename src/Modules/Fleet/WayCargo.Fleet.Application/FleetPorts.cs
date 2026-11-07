using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Fleet.Contracts.V1;

namespace WayCargo.Fleet.Application;

public interface IVehicleStore : IVehicleReadService
{
    Task<ImmutableArray<VehicleSpecSnapshot>> ListAsync(Guid ownerId, Guid? afterId, int limit, CancellationToken ct);
    Task InsertAsync(VehicleSpecSnapshot snapshot, CancellationToken ct);
    Task UpdateAsync(VehicleSpecSnapshot snapshot, long expectedVersion, CancellationToken ct);
}

public sealed record FleetRequestKey(Guid ActorId, string Operation, string Key, string RequestHash);
public sealed record FleetReplay(string RequestHash, VehicleSpecSnapshot Response);

// Host adapter owns the shared READ COMMITTED transaction. Failed results roll it back.
public interface IFleetCommandScope
{
    Task<Result<VehicleSpecSnapshot>> ExecuteAsync(
        Func<CancellationToken, Task<Result<VehicleSpecSnapshot>>> command, CancellationToken ct);

    // Null means the key was reserved in the current transaction.
    Task<FleetReplay?> ReserveAsync(FleetRequestKey request, CancellationToken ct);
    Task CompleteAsync(FleetRequestKey request, VehicleSpecSnapshot response, CancellationToken ct);
    Task AppendAsync(IntegrationEvent<VehicleRevised> revision, CancellationToken ct);
}
