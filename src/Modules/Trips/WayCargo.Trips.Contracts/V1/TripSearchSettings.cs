using WayCargo.BuildingBlocks.Application;

namespace WayCargo.Trips.Contracts.V1;

public sealed record TripSearchSettings(int SearchRadiusKm = TripSearchRadius.DefaultKm,
    long MaxExtraMeters = TripSearchSettings.DefaultExtraMeters,
    long MaxExtraSeconds = TripSearchSettings.DefaultExtraSeconds,
    long FrozenHorizonSeconds = TripSearchSettings.DefaultFrozenSeconds)
{
    public const long DefaultExtraMeters = 50_000;
    public const long DefaultExtraSeconds = 7_200;
    public const long DefaultFrozenSeconds = 1_800;

    public void Validate()
    {
        if (SearchRadiusKm is < TripSearchRadius.MinimumKm or > TripSearchRadius.MaximumKm ||
            MaxExtraMeters is < 0 or > 10_000_000 ||
            MaxExtraSeconds is < 0 or > 604_800 || FrozenHorizonSeconds is < 0 or > 604_800)
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }
    }
}
