using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;

namespace WayCargo.Routing.Contracts.V1;

public sealed record GeocodeCandidate(Point Point, string Label, string? CountryCode,
    string? Region, string? Kind, double? Confidence, string? TimeZoneId, string? ProviderPlaceId);

public interface IGeocoder
{
    Task<ImmutableArray<GeocodeCandidate>> SearchAsync(string text, int limit, CancellationToken ct);
    Task<GeocodeCandidate?> ReverseAsync(Point point, CancellationToken ct);
}

public interface IAddressAutocompleteProvider
{
    Task<ImmutableArray<GeocodeCandidate>> SuggestAsync(string text, int limit, CancellationToken ct);
}

public sealed record TruckProfile(SizeMm? Exterior, decimal? GrossKg, string Revision);

public sealed record RouteRequest(ImmutableArray<Point> Stops, TruckProfile Profile);

public sealed record MatrixRequest(ImmutableArray<Point> Sources, ImmutableArray<Point> Targets,
    TruckProfile Profile);

public sealed record Leg(long DistanceMeters, long DrivingSeconds);

public enum Territory
{
    DomesticConfirmed,
    ForeignDetected,
    Unknown
}

public sealed record RouteResult(ImmutableArray<ImmutableArray<Point>> Lines,
    ImmutableArray<Leg> Legs, Leg Total, Territory Territory, bool? HasFerry, bool? HasToll,
    Money? KnownTollCost, string ProviderRevision, string? Dataset, ImmutableArray<string> Warnings);

public sealed record Cell(int SourceIndex, int TargetIndex, Leg? Estimate);

public interface IRoutingProvider
{
    Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct);
    Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest request, CancellationToken ct);
}
