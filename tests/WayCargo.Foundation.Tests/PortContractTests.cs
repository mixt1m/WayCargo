using System.Reflection;

using WayCargo.Administration.Contracts.V1;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Reviews.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Foundation.Tests;

public sealed class PortContractTests
{
    [Fact]
    public void PortsMatchTheV1Catalog()
    {
        const string catalog = """
            ICurrentActor: Guid? UserId { get; }
            IActorReader: Task<ActorSnapshot?> GetAsync(Guid userId, ReadMode mode, CancellationToken ct);
            IPublicProfileReader: Task<PublicUserProfile?> GetAsync(Guid userId, CancellationToken ct);
            IContactReader: Task<UserContact?> GetAsync(Guid userId, CancellationToken ct);
            ICargoTitleReader: Task<ImmutableDictionary<Guid, string>> GetAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct);
            ICargoReadService: Task<CargoSnapshot?> GetAsync(Guid cargoId, ReadMode mode, CancellationToken ct); Task<ImmutableArray<CargoSnapshot>> GetPublishedAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct); Task<ImmutableDictionary<Guid, long>> GetPublishedVersionsAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct);
            ICargoCardProjectionSource: Task<CargoCardRevision?> FindAsync(Guid id, CancellationToken ct); Task<IReadOnlyList<CargoCardRevision>> ScanAsync(Guid? after, int limit, CancellationToken ct);
            ICargoAssignmentPort: Task AssignAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct); Task CancelAssignmentAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct); Task CompleteAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct);
            IVehicleReadService: Task<VehicleSpecSnapshot?> GetAsync(Guid vehicleId, ReadMode mode, CancellationToken ct);
            IGeocoder: Task<ImmutableArray<GeocodeCandidate>> SearchAsync(string text, int limit, CancellationToken ct); Task<GeocodeCandidate?> ReverseAsync(Point point, CancellationToken ct);
            IAddressAutocompleteProvider: Task<ImmutableArray<GeocodeCandidate>> SuggestAsync(string text, int limit, CancellationToken ct);
            IRoutingProvider: Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct); Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest request, CancellationToken ct);
            ILoadFeasibilityStrategy: PackingResult Solve(PackingInput input, int maxExpansions, CancellationToken ct);
            ILoadPlanVerifier: Verification Verify(PackingInput input, PackingPlan plan, CancellationToken ct);
            ITripSnapshotReader: Task<TripSnapshot?> GetAsync(Guid tripId, ReadMode mode, CancellationToken ct); Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct);
            ITripAvailabilityReader: Task<TripAvailability> GetAsync(Guid driverId, Guid vehicleId, Window interval, CancellationToken ct);
            IInitialTripPlanner: Task<RoutePlanSnapshot> BuildAsync(VehicleSpecSnapshot vehicle, CargoSnapshot cargo, ImmutableArray<Stop> stops, Window interval, ImmutableArray<Window> unavailable, CancellationToken ct);
            IInitialTripPort: Task CreateAsync(InitialTripAssignment assignment, CargoSnapshot cargo, CancellationToken ct); Task CancelAsync(Guid tripId, long expectedVersion, Guid orderId, CancellationToken ct);
            ITripPlanPort: Task ApplyAssignmentAsync(TripChange change, CargoSnapshot assignedCargo, CancellationToken ct); Task RemoveAssignmentAsync(TripChange change, CancellationToken ct);
            ITripOrderLifecyclePort: Task CompleteStopAsync(Guid tripId, long expectedVersion, Guid orderId, Guid stopId, StopKind kind, DateTimeOffset occurredAt, CancellationToken ct);
            IRecommendationReader: Task<RecommendationSnapshot?> GetAsync(Guid recommendationId, Guid driverId, CancellationToken ct);
            IRecommendationRevalidator: Task<RecommendationSnapshot> RecalculateAsync(RecommendationSnapshot submitted, CargoSnapshot cargo, TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct);
            IPrimaryCargoCalculationReader: Task<PrimaryCargoCalculation> GetCurrentAsync(Guid driverId, Guid calculationId, CancellationToken ct);
            IPrimaryCargoRevalidator: Task<PrimaryCargoCalculation> RecalculateAsync(PrimaryCargoCalculation submitted, CancellationToken ct);
            ITripReplanner: Task<RemainingPlan> WithoutOrderAsync(TripSnapshot trip, VehicleSpecSnapshot vehicle, Guid orderId, CancellationToken ct);
            IOrderReadService: Task<OrderAccessSnapshot?> GetAsync(Guid orderId, ReadMode mode, CancellationToken ct);
            ITripOrderStatusReader: Task<bool> HasOutstandingOrdersAsync(Guid tripId, CancellationToken ct);
            IShipperReputationReader: Task<ReputationSummary> GetSummaryAsync(Guid shipperId, CancellationToken ct); Task<ReputationPage> GetPageAsync(Guid shipperId, int limit, ReviewPosition? after, CancellationToken ct);
            IOrderHistoryProjectionSource: Task<Int64?> GetCurrentVersionAsync(Guid orderId, CancellationToken ct); Task<IReadOnlyList<OrderHistoryRevision>> ReadAsync(Guid orderId, long after, long through, int limit, CancellationToken ct); Task<IReadOnlyList<OrderHistoryRevision>> ScanAsync(OrderHistoryPosition? after, int limit, CancellationToken ct);
            ITrackingAccessPolicy: Task<Window?> GetVisibleWindowAsync(Guid orderId, Guid viewerId, CancellationToken ct);
            IApplicationInvalidationPort: Task InvalidateForCargoAsync(Guid cargoId, long newCargoVersion, string reason, CancellationToken ct);
            IOrderDisputePort: Task SetOpenDisputeAsync(Guid orderId, long expectedVersion, bool isOpen, CancellationToken ct);
            IDocumentReader: Task<DocumentSnapshot?> GetAsync(Guid documentId, ReadMode mode, CancellationToken ct); Task<DocumentEligibility?> GetEligibilityAsync(Guid driverId, Guid vehicleId, ReadMode mode, CancellationToken ct);
            IAdministrativeAuditWriter: Task AppendAsync(AdministrativeAction action, CancellationToken ct);
            """;
        string[] expected = catalog.Split('\n').Select(static line => line.Trim()).ToArray();

        Type[] owners = [typeof(DisputeChanged),
            typeof(ICargoReadService),
            typeof(IDocumentReader),
            typeof(IVehicleReadService),
            typeof(ICurrentActor),
            typeof(IRecommendationReader),
            typeof(IOrderReadService),
            typeof(ILoadPlanVerifier),
            typeof(ReviewModerated),
            typeof(IRoutingProvider),
            typeof(ITripReplanner)];
        Type[] interfaces = owners.SelectMany(static owner => owner.Assembly.GetExportedTypes())
            .Where(static type => type.IsInterface).ToArray();
        Assert.Equal(expected.Length, interfaces.Length);
        Assert.All(interfaces, static type => Assert.EndsWith(".Contracts.V1", type.Namespace));

        var nullability = new NullabilityInfoContext();
        string[] actual = interfaces.Select(port =>
        {
            var methods = port.GetMethods().Where(static method => !method.IsSpecialName)
                .Select(method => $"{Name(nullability.Create(method.ReturnParameter))} {method.Name}(" +
                    string.Join(", ", method.GetParameters().Select(parameter =>
                        $"{Name(nullability.Create(parameter))} {parameter.Name}")) + ");");
            var properties = port.GetProperties().Select(property =>
                $"{Name(nullability.Create(property))} {property.Name} {{ get; }}");
            Assert.All(port.GetProperties(), static property => Assert.False(property.CanWrite));
            return $"{port.Name}: {string.Join(" ", methods.Concat(properties))}";
        }).ToArray();

        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    private static string Name(NullabilityInfo info)
    {
        Type type = info.Type;
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return underlying.Name + "?";
        }

        string name = type == typeof(long) ? "long" :
            type == typeof(int) ? "int" :
            type == typeof(string) ? "string" :
            type == typeof(bool) ? "bool" : type.Name.Split('`')[0];
        if (type.IsGenericType)
        {
            name += $"<{string.Join(", ", info.GenericTypeArguments.Select(Name))}>";
        }

        return info.ReadState == NullabilityState.Nullable ? name + "?" : name;
    }
}
