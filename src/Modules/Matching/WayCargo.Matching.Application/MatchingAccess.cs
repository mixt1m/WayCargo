using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Application;

public sealed class MatchingAccess(IActorReader actors, ITripSnapshotReader trips, IVehicleReadService vehicles,
    IDocumentReader documents)
{
    public async Task DriverAsync(Guid id, CancellationToken ct) => await DriverSnapshotAsync(id, ct);

    public async Task<ActorSnapshot> DriverSnapshotAsync(Guid id, CancellationToken ct)
    {
        if (await actors.GetAsync(id, ReadMode.Snapshot, ct) is not { Enabled: true, EmailConfirmed: true } actor ||
            actor.Id != id || !actor.Roles.Contains(BusinessRole.Driver)) throw new ContractFailure(ErrorCodes.Forbidden);
        return actor;
    }

    public async Task<(TripSnapshot Trip, VehicleSpecSnapshot Vehicle)> InputsAsync(Guid driver, Guid tripId,
        CancellationToken ct)
    {
        await DriverAsync(driver, ct);
        if (await trips.GetAsync(tripId, ReadMode.Snapshot, ct) is not { } trip || trip.Id != tripId || trip.DriverId != driver)
            throw new ContractFailure(ErrorCodes.NotFound);
        if (await vehicles.GetAsync(trip.VehicleId, ReadMode.Snapshot, ct) is not { Active: true } vehicle ||
            vehicle.Id != trip.VehicleId || vehicle.DriverId != driver || trip.State is not (TripState.Active or TripState.Planned))
            throw new ContractFailure(ErrorCodes.StateConflict);
        // The Trips reader validates its bound vehicle version. Re-read after Fleet so a
        // concurrent replan/revision cannot combine two independently valid snapshots.
        if (await trips.GetAsync(tripId, ReadMode.Snapshot, ct) is not { } checkedTrip || checkedTrip.Version != trip.Version)
            throw new ContractFailure(ErrorCodes.StaleVersion);
        await RequireEligibilityAsync(driver, vehicle.Id, ct);
        return (trip, vehicle);
    }

    public async Task RequireEligibilityAsync(Guid driver, Guid vehicleId, CancellationToken ct) =>
        await EligibilityAsync(driver, vehicleId, ct);

    public async Task<DocumentEligibility> EligibilityAsync(Guid driver, Guid vehicleId, CancellationToken ct)
    {
        var eligibility = await documents.GetEligibilityAsync(driver, vehicleId, ReadMode.Snapshot, ct);
        if (eligibility is not { DriverDocumentVersion: > 0, VehicleDocumentVersion: > 0 } ||
            eligibility.DriverDocumentId == Guid.Empty || eligibility.VehicleDocumentId == Guid.Empty ||
            eligibility.DriverDocumentId == eligibility.VehicleDocumentId)
            throw new ContractFailure(ErrorCodes.Forbidden);
        return eligibility;
    }

    public async Task<bool> IsCurrentAsync(Guid driver, Guid tripId, long tripVersion, long vehicleVersion,
        double? legacyRadius, CancellationToken ct)
    {
        try
        {
            var trip = await trips.GetAsync(tripId, ReadMode.Snapshot, ct);
            return trip is not null && trip.DriverId == driver && trip.Version == tripVersion &&
                (!legacyRadius.HasValue || legacyRadius == trip.SearchRadiusMeters) &&
                await vehicles.GetAsync(trip.VehicleId, ReadMode.Snapshot, ct) is { Active: true } vehicle &&
                vehicle.DriverId == driver && vehicle.Version == vehicleVersion;
        }
        catch (ContractFailure e) when (e.Code is ErrorCodes.StaleVersion or ErrorCodes.StateConflict)
        {
            return false;
        }
    }
}
