using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;

namespace WayCargo.Trips.Contracts.V1;

public enum TripFinishMode { Fixed, Flexible }

public sealed record TripSearchSettings(int SearchRadiusKm = TripSearchRadius.DefaultKm,
    long MaxExtraMeters = TripSearchSettings.DefaultExtraMeters,
    long MaxExtraSeconds = TripSearchSettings.DefaultExtraSeconds,
    long FrozenHorizonSeconds = TripSearchSettings.DefaultFrozenSeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TripFinishMode? FinishMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxFinishDistanceKm = null)
{
    public const long DefaultExtraMeters = 50_000;
    public const long DefaultExtraSeconds = 7_200;
    public const long DefaultFrozenSeconds = 1_800;
    public const int DefaultFinishDistanceKm = 50;

    public void Validate()
    {
        if (SearchRadiusKm is < TripSearchRadius.MinimumKm or > TripSearchRadius.MaximumKm ||
            MaxExtraMeters is < 0 or > 10_000_000 ||
            MaxExtraSeconds is < 0 or > 604_800 || FrozenHorizonSeconds is < 0 or > 604_800 ||
            FinishMode is not (null or TripFinishMode.Fixed or TripFinishMode.Flexible) ||
            MaxFinishDistanceKm is < 0 or > 500)
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }
    }
}

public sealed record FlexibleFinish(Place Reference, int MaxDistanceKm)
{
    public bool Includes(Point location)
    {
        var origin = Reference.Location;
        if (origin == location) return true;
        const double radians = Math.PI / 180;
        const double earthRadiusKm = 6371.0088;
        var latitude = Math.Sin((location.Latitude - origin.Latitude) * radians / 2);
        var longitude = Math.Sin((location.Longitude - origin.Longitude) * radians / 2);
        var haversine = latitude * latitude + Math.Cos(origin.Latitude * radians) *
            Math.Cos(location.Latitude * radians) * longitude * longitude;
        return 2 * earthRadiusKm * Math.Asin(Math.Sqrt(Math.Clamp(haversine, 0, 1))) <= MaxDistanceKm;
    }

    public Stop AfterDelivery(Stop end, Stop delivery, DateTimeOffset? independentLatestEnd = null) =>
        end with
        {
            Visit = independentLatestEnd is { } latest
                ? new(delivery.Visit.Place, new(end.Visit.Window.Start, latest), 0)
                : end.Visit with { Place = delivery.Visit.Place }
        };

    public bool Allows(Stop end, Stop delivery, bool independent = false) =>
        end is { State: StopState.Pending, ActualAt: null } &&
        (independent || end.Visit.ServiceSeconds == 0) &&
        delivery is { Kind: StopKind.Delivery, State: StopState.Pending or StopState.Arrived } &&
        end.Visit.Place.Location != delivery.Visit.Place.Location && Includes(delivery.Visit.Place.Location);
}
