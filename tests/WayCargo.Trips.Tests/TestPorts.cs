using System.Collections.Immutable;
using System.Data.Common;
using System.Text.Json;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;
using WayCargo.Trips.Infrastructure;

namespace WayCargo.Trips.Tests;

internal sealed class TestScope(NpgsqlDataSource data, TestPorts ports) : ITripsCommandScope, ITripsPostgresScope
{
    public DbTransaction? CurrentTransaction { get; private set; }

    public async Task<Trip> ExecuteAsync(Func<CancellationToken, Task<Trip>> command, CancellationToken ct)
    {
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        CurrentTransaction = transaction;
        try
        {
            var result = await command(ct);
            await transaction.CommitAsync(ct);
            return result;
        }
        finally
        {
            CurrentTransaction = null;
        }
    }

    public async Task<TripReplay?> FindReplayAsync(TripRequest request, CancellationToken ct)
    {
        await using var sql = Create("""
            SELECT hash,response FROM trips_test.requests WHERE actor=$1 AND operation=$2 AND key=$3
            """, request.DriverId, request.Operation, request.Key);
        await using var reader = await sql.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && !reader.IsDBNull(1)
            ? new(reader.GetString(0), JsonSerializer.Deserialize<Trip>(reader.GetString(1), WireJson.Options)!) : null;
    }

    public async Task<TripReplay?> ReserveAsync(TripRequest request, CancellationToken ct)
    {
        await using var sql = Create("""
            INSERT INTO trips_test.requests (actor,operation,key,hash) VALUES ($1,$2,$3,$4)
            ON CONFLICT DO NOTHING
            """, request.DriverId, request.Operation, request.Key, request.Hash);
        return await sql.ExecuteNonQueryAsync(ct) == 1 ? null : await FindReplayAsync(request, ct);
    }

    public async Task CompleteAsync(TripRequest request, Trip response, CancellationToken ct)
    {
        await using var sql = Create("""
            UPDATE trips_test.requests SET response=CAST($4 AS jsonb) WHERE actor=$1 AND operation=$2 AND key=$3
            """, request.DriverId, request.Operation, request.Key, JsonSerializer.Serialize(response, WireJson.Options));
        await sql.ExecuteNonQueryAsync(ct);
    }

    public async Task AppendAsync(IntegrationEvent<TripChanged> message, CancellationToken ct)
    {
        await using var sql = Create("INSERT INTO trips_test.events VALUES ($1,$2,$3)", message.AggregateId,
            message.AggregateVersion, message.Type);
        await sql.ExecuteNonQueryAsync(ct);
    }

    public Task<DateTimeOffset> UtcNowAsync(CancellationToken ct) => Task.FromResult(ports.Now);

    private NpgsqlCommand Create(string query, params object[] parameters)
    {
        var command = CurrentTransaction?.Connection is NpgsqlConnection connection
            ? new NpgsqlCommand(query, connection, (NpgsqlTransaction)CurrentTransaction) : data.CreateCommand(query);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        return command;
    }
}

internal sealed class TestPorts : IActorReader, IVehicleReadService, IDocumentReader, IRoutingProvider, ITripOrderStatusReader
{
    public Guid Driver { get; } = Guid.NewGuid();
    public Guid Other { get; } = Guid.NewGuid();
    public Guid Shipper { get; } = Guid.NewGuid();
    public Guid Vehicle { get; } = Guid.NewGuid();
    public bool Eligible { get; set; } = true;
    public int RouteCalls { get; private set; }
    public DateTimeOffset Now { get; set; } = TripTests.Start.AddHours(1);
    public long VehicleVersion { get; set; } = 1;
    public bool OutstandingOrders { get; set; }
    public VehicleSpecSnapshot Spec => new(Vehicle, VehicleVersion, Driver, true, "Box",
        new(4000, 2000, 2000), new(0,0,2000,2000), 1000, 3500, new(6000,2400,3200), 1000,
        [new(0,500,2000),new(4000,500,2000)], null, []);

    Task<ActorSnapshot?> IActorReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
        Task.FromResult<ActorSnapshot?>(new(id, 1, true, true, id == Shipper ? [BusinessRole.Shipper] : [BusinessRole.Driver]));

    Task<VehicleSpecSnapshot?> IVehicleReadService.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
        Task.FromResult(id == Vehicle ? Spec : null);

    public Task<DocumentEligibility?> GetEligibilityAsync(Guid driverId, Guid vehicleId, ReadMode mode, CancellationToken ct) =>
        Task.FromResult<DocumentEligibility?>(Eligible ? new(Guid.NewGuid(), 1, Guid.NewGuid(), 1) : null);

    Task<DocumentSnapshot?> IDocumentReader.GetAsync(Guid id, ReadMode mode, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct)
    {
        RouteCalls++;
        return Task.FromResult(TripTests.Route(request.Stops));
    }

    public Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest request, CancellationToken ct) =>
        Task.FromResult(request.Sources.SelectMany((_,i) => request.Targets.Select((_,j) =>
            new Cell(i,j,new(1000,1200)))).ToImmutableArray());

    public Task<bool> HasOutstandingOrdersAsync(Guid tripId, CancellationToken ct) =>
        Task.FromResult(OutstandingOrders);
}

internal sealed class EmptyPacking : ILoadFeasibilityStrategy, ILoadPlanVerifier
{
    public PackingResult Solve(PackingInput input, int maxExpansions, CancellationToken ct) =>
        input.Pieces.IsEmpty && input.Onboard.IsEmpty && input.RemainingMoves.IsEmpty
            ? new(PackingStatus.Feasible, new("synthetic", "empty", []), [])
            : new(PackingStatus.NeedsManualReview, null, ["Non-empty test plan"]);

    public Verification Verify(PackingInput input, PackingPlan plan, CancellationToken ct) =>
        new(input.Pieces.IsEmpty && plan.Steps.IsEmpty, []);
}
