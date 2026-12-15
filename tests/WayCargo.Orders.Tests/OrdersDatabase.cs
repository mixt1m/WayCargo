using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Application;
using WayCargo.Orders.Infrastructure;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.TestKit;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Orders.Tests;

public sealed class OrdersDatabase : IAsyncLifetime
{
    public TestDatabase Database { get; } = new();
    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        if (!Database.Available) return;
        await Database.MigrateAsync(source => new OrdersDbContext(TestDatabase.Configure<OrdersDbContext>(source, OrdersDbContext.Configure)));
        await Database.ScalarAsync<object>("CREATE TABLE public.test_inputs (id uuid PRIMARY KEY, payload jsonb NOT NULL)");
    }
    public Task DisposeAsync() => Database.DisposeAsync();
}

internal sealed class TestCurrentActor : ICurrentActor { public Guid? UserId { get; set; } }

// Test-only contract adapters. Authoritative inputs and mutations live in real PostgreSQL and use
// the same transaction as Orders. These are not end-to-end tests of the real Cargo/Trips modules.
internal sealed class SqlPorts(PostgresUnitOfWork scope, Scenario scenario) : IActorReader, ICargoReadService,
    IVehicleReadService, ITripSnapshotReader, IDocumentReader, ICargoAssignmentPort, ITripPlanPort,
    IRecommendationReader, IRecommendationRevalidator, ITripReplanner, ITripOrderLifecyclePort, ICargoTitleReader, IContactReader,
    IPrimaryCargoCalculationReader, IPrimaryCargoRevalidator, IInitialTripPort, ITripAvailabilityReader
{
    public Task<ImmutableDictionary<Guid, string>> GetAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct) =>
        Task.FromResult(cargoIds.ToImmutableDictionary(id => id, _ => "Synthetic cargo"));
    Task<UserContact?> IContactReader.GetAsync(Guid userId, CancellationToken ct) =>
        Task.FromResult<UserContact?>(userId == scenario.Shipper
            ? new("Synthetic Shipper", null, "shipper@waycargo.test")
            : new("Synthetic Driver", "+7 900 000-00-00", "driver@waycargo.test"));

    public async Task<T?> Read<T>(Guid id, ReadMode mode, CancellationToken ct)
    {
        if (mode == ReadMode.ForUpdate) scope.RequireTransaction();
        await using var command = scope.CreateCommand("SELECT payload::text FROM public.test_inputs WHERE id=$1" +
            (mode == ReadMode.ForUpdate ? " FOR UPDATE" : ""));
        command.Parameters.AddWithValue(id);
        return await command.ExecuteScalarAsync(ct) is string json ? JsonSerializer.Deserialize<T>(json, WireJson.Options) : default;
    }
    public async Task Write<T>(Guid id, T value, CancellationToken ct)
    {
        scope.RequireTransaction();
        await using var command = scope.CreateCommand("UPDATE public.test_inputs SET payload=$2::jsonb WHERE id=$1");
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(JsonSerializer.Serialize(value, WireJson.Options));
        await command.ExecuteNonQueryAsync(ct);
    }
    Task<ActorSnapshot?> IActorReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) => Read<ActorSnapshot>(id, mode, ct);
    Task<CargoSnapshot?> ICargoReadService.GetAsync(Guid id, ReadMode mode, CancellationToken ct) => Read<CargoSnapshot>(id, mode, ct);
    Task<VehicleSpecSnapshot?> IVehicleReadService.GetAsync(Guid id, ReadMode mode, CancellationToken ct) => Read<VehicleSpecSnapshot>(id, mode, ct);
    Task<TripSnapshot?> ITripSnapshotReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) => Read<TripSnapshot>(id, mode, ct);
    Task<DocumentSnapshot?> IDocumentReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) => Read<DocumentSnapshot>(id, mode, ct);
    public Task<DocumentEligibility?> GetEligibilityAsync(Guid driverId, Guid vehicleId, ReadMode mode, CancellationToken ct) =>
        Read<DocumentEligibility>(scenario.DocumentKeys[vehicleId], mode, ct);
    public Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct) => Task.FromResult(false);
    public Task<ImmutableArray<CargoSnapshot>> GetPublishedAsync(ImmutableArray<Guid> ids, CancellationToken ct) => throw new NotSupportedException();
    public async Task AssignAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct)
    {
        var cargo = (await Read<CargoSnapshot>(cargoId, ReadMode.ForUpdate, ct))!;
        if (cargo.Version != expectedVersion || cargo.State != CargoState.Published) throw new ContractFailure(ErrorCodes.StaleVersion);
        await Write(cargoId, cargo with { Version = cargo.Version + 1, State = CargoState.Assigned }, ct);
        if (scenario.FailAfterCargo) throw new InvalidOperationException("Injected failure after Cargo write.");
    }
    public async Task ApplyAssignmentAsync(TripChange change, CargoSnapshot assignedCargo, CancellationToken ct)
    {
        var trip = (await Read<TripSnapshot>(change.TripId, ReadMode.ForUpdate, ct))!;
        if (trip.Version != change.ExpectedVersion) throw new ContractFailure(ErrorCodes.StaleVersion);
        await Write(trip.Id, trip with { Version = trip.Version + 1, CurrentRoute = change.NextRoute,
            Commitments = trip.Commitments.Add(assignedCargo) }, ct);
        if (scenario.FailAfterTrip) throw new InvalidOperationException("Injected failure after Trips write.");
    }
    public Task CancelAssignmentAsync(Guid id, long version, Guid orderId, CancellationToken ct) =>
        ChangeCargoAsync(id, version, CargoState.Published, ct);
    public Task CompleteAsync(Guid id, long version, Guid orderId, CancellationToken ct) =>
        ChangeCargoAsync(id, version, CargoState.Completed, ct);

    private async Task ChangeCargoAsync(Guid id, long version, CargoState state, CancellationToken ct)
    {
        var cargo = (await Read<CargoSnapshot>(id, ReadMode.ForUpdate, ct))!;
        if (cargo.Version != version || cargo.State != CargoState.Assigned) throw new ContractFailure(ErrorCodes.StaleVersion);
        await Write(id, cargo with { Version = version + 1, State = state }, ct);
        if (scenario.FailAfterCargo) throw new InvalidOperationException("Injected failure after Cargo write.");
    }

    public async Task<RemainingPlan> WithoutOrderAsync(TripSnapshot trip, VehicleSpecSnapshot vehicle,
        Guid orderId, CancellationToken ct)
    {
        Assert.Null(scope.CurrentTransaction);
        if (scenario.BeforeRecalculate is { } hook) await hook(ct);
        return new(trip.CurrentRoute with { Version = trip.CurrentRoute.Version + 1,
            Stops = [.. trip.CurrentRoute.Stops.Where(item => item.Stop.OrderId != orderId)] },
            new("test", "input", []), "test");
    }

    public async Task RemoveAssignmentAsync(TripChange change, CancellationToken ct)
    {
        var trip = (await Read<TripSnapshot>(change.TripId, ReadMode.ForUpdate, ct))!;
        Assert.Equal(change.ExpectedVersion, trip.Version);
        Assert.Equal(trip.CurrentRoute.Stops.Where(item => item.Stop.OrderId != change.OrderId), change.NextRoute.Stops);
        await Write(trip.Id, trip with { Version = trip.Version + 1, CurrentRoute = change.NextRoute,
            Commitments = [.. trip.Commitments.Where(item => item.Id != change.CargoId)] }, ct);
        if (scenario.FailAfterTrip) throw new InvalidOperationException("Injected failure after Trips write.");
    }

    public async Task CompleteStopAsync(Guid tripId, long expectedVersion, Guid orderId, Guid stopId,
        StopKind kind, DateTimeOffset occurredAt, CancellationToken ct)
    {
        var trip = (await Read<TripSnapshot>(tripId, ReadMode.ForUpdate, ct))!;
        var next = trip.CurrentRoute.Stops.FirstOrDefault(item => item.Stop.State != StopState.Completed);
        if (trip.Version != expectedVersion || next is null || next.Stop.Id != stopId ||
            next.Stop.Kind != kind || next.Stop.OrderId != orderId) throw new ContractFailure(ErrorCodes.StateConflict);
        var route = trip.CurrentRoute with { Stops = trip.CurrentRoute.Stops.SetItem(trip.CurrentRoute.Stops.IndexOf(next),
            next with { Stop = next.Stop with { State = StopState.Completed, ActualAt = occurredAt } }) };
        await Write(tripId, trip with { Version = trip.Version + 1, CurrentRoute = route }, ct);
        if (scenario.FailAfterTrip) throw new InvalidOperationException("Injected failure after Trips write.");
    }
    public Task<RecommendationSnapshot?> GetAsync(Guid id, Guid driverId, CancellationToken ct) => Task.FromResult(
        scenario.Recommendations.TryGetValue(id, out var item) && item.Terms.DriverId == driverId ? item : null);
    public async Task<RecommendationSnapshot> RecalculateAsync(RecommendationSnapshot submitted, CargoSnapshot cargo,
        TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct)
    {
        Assert.Null(scope.CurrentTransaction);
        if (scenario.BeforeRecalculate is { } hook) await hook(ct);
        if (scenario.ProviderFailure is { } error) throw new ContractFailure(error);
        var result = submitted with { Inputs = submitted.Inputs with { CargoVersion = cargo.Version, TripVersion = trip.Version, VehicleVersion = vehicle.Version } };
        if (scenario.ChangeTerms) result = result with { Terms = result.Terms with { TermsHash = "changed" } };
        return result with { PlanHash = WireJson.Sha256(PlanHashInput.Create(result.Inputs, result.ProposedRoute, result.Packing, [])) };
    }

    public Task<PrimaryCargoCalculation> GetCurrentAsync(Guid driverId, Guid calculationId, CancellationToken ct)
    {
        if (!scenario.PrimaryCalculations.TryGetValue(calculationId, out var item) || item.Terms.DriverId != driverId)
            throw new ContractFailure(ErrorCodes.NotFound);
        if (item.ValidUntil <= DateTimeOffset.UtcNow) throw new ContractFailure(ErrorCodes.Expired);
        return Task.FromResult(item);
    }

    public Task<PrimaryCargoCalculation> RecalculateAsync(PrimaryCargoCalculation submitted, CancellationToken ct)
    {
        Assert.Null(scope.CurrentTransaction);
        if (scenario.ProviderFailure is { } failure) throw new ContractFailure(failure);
        return Task.FromResult(scenario.ChangeTerms
            ? submitted with { Terms = submitted.Terms with { TermsHash = "changed" } }
            : submitted);
    }
    public Task CreateAsync(InitialTripAssignment assignment, CargoSnapshot cargo, CancellationToken ct) =>
        throw new NotSupportedException();
    public Task CancelAsync(Guid tripId, long expectedVersion, Guid orderId, CancellationToken ct) =>
        throw new NotSupportedException();
    public Task<TripAvailability> GetAsync(Guid driverId, Guid vehicleId, Window interval, CancellationToken ct) =>
        Task.FromResult(new TripAvailability(false, false));
}

internal sealed class Scenario : IAsyncDisposable
{
    private Scenario(OrdersDatabase fixture, OrdersSettings settings)
    {
        Database = fixture.Database;
        var services = new ServiceCollection();
        Register(services, settings);
        Provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
    public void Register(IServiceCollection services, OrdersSettings settings)
    {
        services.AddSingleton(Database.DataSource);
        services.AddSingleton(this);
        services.AddSingleton(settings);
        services.AddOrdersModule(new ConfigurationBuilder().Build());
        services.AddScoped<TestCurrentActor>();
        services.AddScoped<ICurrentActor>(sp => sp.GetRequiredService<TestCurrentActor>());
        services.AddScoped<SqlPorts>();
        services.AddScoped<IActorReader>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<ICargoReadService>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<ICargoTitleReader>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<IContactReader>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<IVehicleReadService>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<ITripSnapshotReader>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<IDocumentReader>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<ICargoAssignmentPort>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<ITripPlanPort>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<ITripReplanner>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<ITripOrderLifecyclePort>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<IRecommendationReader>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<IRecommendationRevalidator>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<IPrimaryCargoCalculationReader>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<IPrimaryCargoRevalidator>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<IInitialTripPort>(sp => sp.GetRequiredService<SqlPorts>());
        services.AddScoped<ITripAvailabilityReader>(sp => sp.GetRequiredService<SqlPorts>());
    }
    public ServiceProvider Provider { get; }
    public TestDatabase Database { get; }
    public ConcurrentDictionary<Guid, RecommendationSnapshot> Recommendations { get; } = new();
    public ConcurrentDictionary<Guid, PrimaryCargoCalculation> PrimaryCalculations { get; } = new();
    public Dictionary<Guid, Guid> DocumentKeys { get; } = new();
    public bool FailAfterCargo { get; set; }
    public bool FailAfterTrip { get; set; }
    public bool ChangeTerms { get; set; }
    public string? ProviderFailure { get; set; }
    public Func<CancellationToken, Task>? BeforeRecalculate { get; set; }
    public CargoSnapshot Cargo { get; private set; } = null!;
    public Guid Shipper => Cargo.ShipperId;
    public RecommendationSnapshot First => Recommendations.Values.OrderBy(item => item.Id).First();
    public RecommendationSnapshot Second => Recommendations.Values.OrderBy(item => item.Id).Last();

    public static async Task<Scenario> CreateAsync(OrdersDatabase fixture, TimeSpan? lifetime = null)
    {
        var scenario = new Scenario(fixture, new OrdersSettings { ApplicationLifetime = lifetime ?? TimeSpan.FromHours(2) });
        var now = DateTimeOffset.UtcNow;
        Visit visit = new(new(new(55, 37), "Synthetic location", "UTC"), new(now.AddMinutes(-1), now.AddDays(1)), 60);
        scenario.Cargo = new(Guid.NewGuid(), 1, Guid.NewGuid(), CargoState.Published, visit, visit, [], 10, 1, new(1000m, "RUB"), now.AddDays(1));
        await scenario.Seed(scenario.Cargo.Id, scenario.Cargo);
        await scenario.Seed(scenario.Shipper, new ActorSnapshot(scenario.Shipper, 1, true, true, [BusinessRole.Shipper]));
        for (int i = 0; i < 2; i++)
        {
            var driver = Guid.NewGuid();
            await scenario.Seed(driver, new ActorSnapshot(driver, 1, true, true, [BusinessRole.Driver]));
            VehicleSpecSnapshot vehicle = new(Guid.NewGuid(), 1, driver, true, "Box", null, null, 1000, 2000, null, 1000, [], null, []);
            await scenario.Seed(vehicle.Id, vehicle);
            var documentKey = Guid.NewGuid();
            scenario.DocumentKeys[vehicle.Id] = documentKey;
            await scenario.Seed(documentKey, new DocumentEligibility(Guid.NewGuid(), 1, Guid.NewGuid(), 1));
            RoutePlanSnapshot route = new(1, [], new([], [], new(0, 0), Territory.DomesticConfirmed, false, false, null, "test", null, []), []);
            TripSnapshot trip = new(Guid.NewGuid(), 1, driver, vehicle.Id, TripState.Planned, new(55, 37), now, now.AddDays(1),
                [], 1000, 1000, 0, new(null, null, null, null, null), route, null, [], []);
            await scenario.Seed(trip.Id, trip);
            RecommendationSnapshot recommendation = new(Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(15), new(1, 1, 1, "test", "test"),
                new(scenario.Cargo.Id, trip.Id, vehicle.Id, driver, scenario.Shipper, scenario.Cargo.OfferPrice, visit.Window, visit.Window, "terms"),
                route with { Version = 2 }, new("test", "input", []), 0, 0, 0, new(new(0m, "RUB"), null, []), "plan", []);
            recommendation = recommendation with { Terms = recommendation.Terms with
                { TermsHash = WireJson.Sha256(TermsHashInput.Create(recommendation, scenario.Cargo, trip, vehicle, [])) } };
            scenario.Recommendations[recommendation.Id] = recommendation;
        }
        return scenario;
    }

    public async Task Seed<T>(Guid id, T value) => await Database.ScalarAsync<object>(
        "INSERT INTO public.test_inputs(id,payload) VALUES ($1,$2::jsonb) ON CONFLICT(id) DO UPDATE SET payload=EXCLUDED.payload",
        id, JsonSerializer.Serialize(value, WireJson.Options));

    public async Task<T> Read<T>(Guid id)
    {
        var json = await Database.ScalarAsync<string>("SELECT payload::text FROM public.test_inputs WHERE id=$1", id);
        return JsonSerializer.Deserialize<T>(json!, WireJson.Options)!;
    }

    public async Task<T> As<T>(Guid actor, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TestCurrentActor>().UserId = actor;
        return await work(scope.ServiceProvider);
    }
    public Task<OrdersReply> Submit(RecommendationSnapshot item, string? key = null) => As(item.Terms.DriverId,
        sp => sp.GetRequiredService<ApplicationCommands>().SubmitAsync(item.Id, Request(item.Terms.DriverId, "submit", key, item.Id.ToString()), default));
    public Task<OrdersReply> Approve(Guid id, string? key = null, Guid? actor = null) => As(actor ?? Shipper,
        sp => sp.GetRequiredService<ApplicationCommands>().ApproveAsync(id, version => version == 1 ? null : new(ErrorCodes.PreconditionFailed),
            Request(actor ?? Shipper, "approve", key, id.ToString()), default));
    public Task<OrdersReply> SubmitPrimary(PrimaryCargoCalculation item, string? key = null) => As(item.Terms.DriverId,
        sp => sp.GetRequiredService<ApplicationCommands>().SubmitPrimaryAsync(item.Id,
            Request(item.Terms.DriverId, "submit", key, item.Id.ToString()), default));

    public async Task<PrimaryCargoCalculation> PrimaryAsync()
    {
        var terms = First.Terms;
        var visit = Cargo.Pickup;
        var departure = DateTimeOffset.UtcNow.AddMinutes(10);
        PrimaryCargoRequest request = new(Cargo.Id, terms.VehicleId, visit.Place, departure, Cargo.ExpiresAt, []);
        var eligibility = await Read<DocumentEligibility>(DocumentKeys[terms.VehicleId]);
        PrimaryCargoInputs inputs = new(Cargo.Version, 1, 1, eligibility.DriverDocumentId, eligibility.DriverDocumentVersion,
            eligibility.VehicleDocumentId, eligibility.VehicleDocumentVersion, "test", "test");
        var plan = First.ProposedRoute with
        {
            Version = 1,
            Stops = [.. new[] { StopKind.Start, StopKind.Pickup, StopKind.Delivery, StopKind.End }.Select(kind =>
                new TimedStop(new(Guid.NewGuid(), kind, StopState.Pending, null, null, visit, null), departure, departure))]
        };
        var packing = First.Packing;
        PrimaryCargoCalculation calculation = new(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(15), request, inputs,
            new(terms.CargoId, terms.VehicleId, terms.DriverId, terms.ShipperId, terms.Price, terms.Pickup, terms.Delivery, "terms"),
            plan, packing, new(new(0m, "RUB"), terms.Price, null, []),
            WireJson.Sha256(new PrimaryCargoPlanHashInput("PrimaryCargoPlan.v1", inputs, plan, packing)), []);
        PrimaryCalculations[calculation.Id] = calculation;
        return calculation;
    }
    public static OrdersRequest Request(Guid actor, string operation, string? key = null, string hash = "request") =>
        new(actor, "application." + operation, key ?? Guid.NewGuid().ToString(), hash);
    public ValueTask DisposeAsync() => Provider.DisposeAsync();
}
