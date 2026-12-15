using System.Diagnostics;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Application;
using WayCargo.Orders.Contracts.V1;
using WayCargo.TestKit;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Orders.Tests;

public sealed class PostgresApplicationsTests(OrdersDatabase fixture) : IClassFixture<OrdersDatabase>
{
    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothSourcesShareThePendingDriverCargoConstraint(bool primaryFirst)
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var primary = await scenario.PrimaryAsync();
        var first = primaryFirst ? await scenario.SubmitPrimary(primary) : await scenario.Submit(scenario.First);
        Assert.Equal(ApplicationState.Pending, first.Application!.State);
        var duplicate = await Attempt(() => primaryFirst ? scenario.Submit(scenario.First) : scenario.SubmitPrimary(primary));
        Assert.Equal(ErrorCodes.StateConflict, duplicate.Error!.Code);
        Assert.Equal(1L, await scenario.Database.ScalarAsync<long>(
            "SELECT count(*) FROM orders.transport_applications WHERE cargo_id=$1", scenario.Cargo.Id));
    }

    [PostgresFact]
    public async Task PrimarySubmissionChecksExpiryAndAuthoritativeVersions()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var primary = await scenario.PrimaryAsync();
        scenario.PrimaryCalculations[primary.Id] = primary with { ValidUntil = DateTimeOffset.UtcNow.AddSeconds(-1) };
        Assert.Equal(ErrorCodes.Expired, (await Attempt(() => scenario.SubmitPrimary(primary))).Error!.Code);
        scenario.PrimaryCalculations[primary.Id] = primary;
        await scenario.Seed(scenario.Cargo.Id, scenario.Cargo with { Version = 2 });
        Assert.Equal(ErrorCodes.StaleVersion, (await Attempt(() => scenario.SubmitPrimary(primary))).Error!.Code);
    }

    [PostgresFact]
    public async Task PrimaryApprovalSeparatesRetryableFailuresChangedTermsAndPendingExpiry()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var primary = await scenario.PrimaryAsync();
        var pending = (await scenario.SubmitPrimary(primary)).Application!;
        foreach (var error in new[] { ErrorCodes.ProviderUnavailable, ErrorCodes.NotFoundWithinBudget })
        {
            scenario.ProviderFailure = error;
            Assert.Equal(error, (await Attempt(() => scenario.Approve(pending.Id, "approve"))).Error!.Code);
            Assert.Equal("Pending", await scenario.Database.ScalarAsync<string>(
                "SELECT state FROM orders.transport_applications WHERE id=$1", pending.Id));
        }
        scenario.ProviderFailure = null;
        scenario.ChangeTerms = true;
        var changed = await scenario.Approve(pending.Id, "approve");
        Assert.Equal(ErrorCodes.TermsChanged, changed.Error!.Code);
        Assert.Equal(ApplicationState.Invalidated, changed.Application!.State);

        var next = (await scenario.SubmitPrimary(primary)).Application!;
        await scenario.Database.ScalarAsync<object>("""
            UPDATE orders.transport_applications
            SET created_at=clock_timestamp()-interval '2 hours', expires_at=clock_timestamp()-interval '1 second'
            WHERE id=$1
            """, next.Id);
        Assert.Equal(ErrorCodes.Expired, (await scenario.Approve(next.Id)).Error!.Code);
        Assert.Equal("Expired", await scenario.Database.ScalarAsync<string>(
            "SELECT state FROM orders.transport_applications WHERE id=$1", next.Id));
        Assert.Equal(0L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM orders.orders WHERE cargo_id=$1", scenario.Cargo.Id));
    }

    [PostgresFact]
    public async Task TwoCarriersSubmitWithoutReservationAndConcurrentApprovalCreatesOneOrder()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var submissions = await Task.WhenAll(scenario.Submit(scenario.First), scenario.Submit(scenario.Second));
        Assert.All(submissions, item => Assert.Equal(ApplicationState.Pending, item.Application!.State));
        Assert.Equal(CargoState.Published, (await scenario.Read<CargoSnapshot>(scenario.Cargo.Id)).State);
        Assert.Equal(1, (await scenario.Read<TripSnapshot>(scenario.First.Terms.TripId)).Version);
        var results = await Task.WhenAll(submissions.Select(item => Attempt(() => scenario.Approve(item.Application!.Id))));
        var winner = Assert.Single(results, item => item.Order is not null);
        Assert.Single(results, item => item.Error is not null);
        Assert.Equal(1L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM orders.orders WHERE cargo_id=$1", scenario.Cargo.Id));
        Assert.Equal(CargoState.Assigned, (await scenario.Read<CargoSnapshot>(scenario.Cargo.Id)).State);
        var loser = new[] { scenario.First, scenario.Second }.Single(item => item.Terms.TripId != winner.Order!.TripId);
        Assert.Equal(1, (await scenario.Read<TripSnapshot>(loser.Terms.TripId)).Version);
        Assert.Equal(2, (await scenario.Read<TripSnapshot>(winner.Order!.TripId)).Version);
        Assert.Equal(2L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM orders.application_history WHERE application_id=$1", winner.Application!.Id));
    }

    [PostgresFact]
    public async Task ConcurrentDuplicateSubmissionAndIdempotentReplay()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var results = await Task.WhenAll(Attempt(() => scenario.Submit(scenario.First, "first")), Attempt(() => scenario.Submit(scenario.First, "second")));
        var created = Assert.Single(results, item => item.Application is not null);
        Assert.Single(results, item => item.Error?.Code == ErrorCodes.StateConflict);
        Assert.Equal(1L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM orders.transport_applications WHERE cargo_id=$1", scenario.Cargo.Id));
        var same = await scenario.Submit(scenario.Second, "same");
        Assert.Equal(same, await scenario.Submit(scenario.Second, "same"));
        var approved = await scenario.Approve(created.Application!.Id, "approve");
        Assert.Equal(approved, await scenario.Approve(created.Application.Id, "approve"));
        Assert.Equal(1L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM platform.outbox WHERE aggregate_id=$1 AND routing_key='order.confirmed.v1'", approved.Order!.Id));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureAfterCargoOrTripRollsBackEveryModuleHistoryOutboxAndKey(bool cargoFailure)
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var application = (await scenario.Submit(scenario.First)).Application!;
        scenario.FailAfterCargo = cargoFailure;
        scenario.FailAfterTrip = !cargoFailure;
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Approve(application.Id, "retry"));
        Assert.Equal(CargoState.Published, (await scenario.Read<CargoSnapshot>(scenario.Cargo.Id)).State);
        Assert.Equal(1, (await scenario.Read<TripSnapshot>(scenario.First.Terms.TripId)).Version);
        Assert.Equal(0L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM orders.orders WHERE cargo_id=$1", scenario.Cargo.Id));
        Assert.Equal(1L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM orders.application_history WHERE application_id=$1", application.Id));
        Assert.Equal(1L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM platform.outbox WHERE aggregate_id=$1", application.Id));
        Assert.Equal(0L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM platform.idempotency WHERE actor_id=$1 AND idempotency_key='retry'", scenario.Shipper));
        scenario.FailAfterCargo = scenario.FailAfterTrip = false;
        Assert.NotNull((await scenario.Approve(application.Id, "retry")).Order);
    }

    [PostgresFact]
    public async Task ExpirationDuringRealCargoLockWaitCommitsExpiredWithoutOrder()
    {
        await using var scenario = await Scenario.CreateAsync(fixture, TimeSpan.FromSeconds(3));
        var application = (await scenario.Submit(scenario.First)).Application!;
        await using var connection = await scenario.Database.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var block = new NpgsqlCommand("SELECT id FROM public.test_inputs WHERE id=$1 FOR UPDATE", connection, transaction))
        {
            block.Parameters.AddWithValue(scenario.Cargo.Id);
            await block.ExecuteScalarAsync();
        }
        var pending = scenario.Approve(application.Id, "expired");
        var timer = Stopwatch.StartNew();
        bool observed = false;
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock' AND query LIKE '%test_inputs%'") > 0)
            { observed = true; break; }
            await Task.Delay(20);
        }
        Assert.True(observed, "The approval must actually wait on the independent connection's row lock.");
        await scenario.Database.ScalarAsync<object>("SELECT pg_sleep(GREATEST(0,EXTRACT(EPOCH FROM ($1::timestamptz-clock_timestamp()))) + 0.05)", application.ExpiresAt);
        await transaction.CommitAsync();
        var result = await pending;
        Assert.Equal(ErrorCodes.Expired, result.Error!.Code);
        Assert.Equal(ApplicationState.Expired, result.Application!.State);
        Assert.Equal(result, await scenario.Approve(application.Id, "expired"));
        Assert.Equal(CargoState.Published, (await scenario.Read<CargoSnapshot>(scenario.Cargo.Id)).State);
    }

    [PostgresFact]
    public async Task ExpiredRecommendationDoesNotExpireSubmittedApplication()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var recommendation = scenario.First with { ValidUntil = DateTimeOffset.UtcNow.AddSeconds(1) };
        scenario.Recommendations[recommendation.Id] = recommendation;
        var application = (await scenario.Submit(recommendation)).Application!;
        await scenario.Database.ScalarAsync<object>("SELECT pg_sleep(GREATEST(0,EXTRACT(EPOCH FROM ($1::timestamptz-clock_timestamp()))) + 0.05)", recommendation.ValidUntil);
        scenario.Recommendations.Clear(); // Approval must use the persisted snapshot, even after cache eviction.
        Assert.NotNull((await scenario.Approve(application.Id)).Order);
    }

    [PostgresTheory]
    [InlineData("TermsChanged")]
    [InlineData("ProvenInfeasible")]
    [InlineData("NeedsManualReview")]
    [InlineData("ProviderUnavailable")]
    [InlineData("NotFoundWithinBudget")]
    public async Task RecalculationDistinguishesTerminalAndRetryableFailures(string failure)
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var application = (await scenario.Submit(scenario.First)).Application!;
        if (failure == ErrorCodes.TermsChanged) scenario.ChangeTerms = true;
        else scenario.ProviderFailure = failure;
        var result = await Attempt(() => scenario.Approve(application.Id));
        Assert.NotNull(result.Error);
        var state = await scenario.Database.ScalarAsync<string>("SELECT state FROM orders.transport_applications WHERE id=$1", application.Id);
        Assert.Equal(failure is ErrorCodes.ProviderUnavailable or ErrorCodes.NotFoundWithinBudget ? "Pending" : "Invalidated", state);
        Assert.Equal(CargoState.Published, (await scenario.Read<CargoSnapshot>(scenario.Cargo.Id)).State);
    }

    [PostgresFact]
    public async Task ChangedTripAfterCalculationRejectsStalePlanWithoutPartialWrites()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var application = (await scenario.Submit(scenario.First)).Application!;
        scenario.BeforeRecalculate = async _ =>
        {
            var trip = await scenario.Read<TripSnapshot>(scenario.First.Terms.TripId);
            await scenario.Seed(trip.Id, trip with { Version = trip.Version + 1 });
        };
        Assert.Equal(ErrorCodes.StaleVersion, (await Attempt(() => scenario.Approve(application.Id))).Error!.Code);
        Assert.Equal("Pending", await scenario.Database.ScalarAsync<string>("SELECT state FROM orders.transport_applications WHERE id=$1", application.Id));
        Assert.Equal(CargoState.Published, (await scenario.Read<CargoSnapshot>(scenario.Cargo.Id)).State);
    }

    [PostgresFact]
    public async Task ChangedEligibilityInvalidatesApplication()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var application = (await scenario.Submit(scenario.First)).Application!;
        var id = scenario.DocumentKeys[scenario.First.Terms.VehicleId];
        var eligibility = await scenario.Read<DocumentEligibility>(id);
        await scenario.Seed(id, eligibility with { DriverDocumentVersion = 2 });
        Assert.Equal(ApplicationState.Invalidated, (await scenario.Approve(application.Id)).Application!.State);
    }

    [PostgresFact]
    public async Task InvalidationIsVersionAwareAndSharesCallersTransaction()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var application = (await scenario.Submit(scenario.First)).Application!;
        await scenario.As(scenario.Shipper, async sp =>
        {
            var scope = sp.GetRequiredService<IOrdersScope>();
            await scope.ExecuteAsync(async ct =>
            {
                await sp.GetRequiredService<ICargoReadService>().GetAsync(scenario.Cargo.Id, ReadMode.ForUpdate, ct);
                await sp.GetRequiredService<IApplicationInvalidationPort>().InvalidateForCargoAsync(scenario.Cargo.Id, 1, "OldMessage", ct);
                return true;
            }, default);
            return true;
        });
        Assert.Equal("Pending", await scenario.Database.ScalarAsync<string>("SELECT state FROM orders.transport_applications WHERE id=$1", application.Id));
        await scenario.As(scenario.Shipper, async sp =>
        {
            await sp.GetRequiredService<IOrdersScope>().ExecuteAsync(async ct =>
            {
                await sp.GetRequiredService<ICargoReadService>().GetAsync(scenario.Cargo.Id, ReadMode.ForUpdate, ct);
                await sp.GetRequiredService<IApplicationInvalidationPort>().InvalidateForCargoAsync(scenario.Cargo.Id, 2, "PriceChanged", ct);
                return true;
            }, default);
            return true;
        });
        Assert.Equal("Invalidated", await scenario.Database.ScalarAsync<string>("SELECT state FROM orders.transport_applications WHERE id=$1", application.Id));
    }

    [PostgresFact]
    public async Task WithdrawRejectAndSweepPersistTerminalHistory()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var first = (await scenario.Submit(scenario.First)).Application!;
        var withdrawn = await scenario.As(scenario.First.Terms.DriverId, sp => sp.GetRequiredService<ApplicationCommands>().FinishAsync(
            first.Id, ApplicationState.Withdrawn, null, _ => null, Scenario.Request(scenario.First.Terms.DriverId, "withdraw"), default));
        Assert.Equal(ApplicationState.Withdrawn, withdrawn.Application!.State);
        var second = (await scenario.Submit(scenario.First)).Application!;
        var rejected = await scenario.As(scenario.Shipper, sp => sp.GetRequiredService<ApplicationCommands>().FinishAsync(
            second.Id, ApplicationState.Rejected, "NotSelected", _ => null, Scenario.Request(scenario.Shipper, "reject"), default));
        Assert.Equal(ApplicationState.Rejected, rejected.Application!.State);
        await using var expiring = await Scenario.CreateAsync(fixture, TimeSpan.FromSeconds(1));
        var due = (await expiring.Submit(expiring.First)).Application!;
        await expiring.Database.ScalarAsync<object>("SELECT pg_sleep(GREATEST(0,EXTRACT(EPOCH FROM ($1::timestamptz-clock_timestamp()))) + 0.05)", due.ExpiresAt);
        await expiring.As(expiring.Shipper, sp => sp.GetRequiredService<ApplicationMaintenance>().SweepAsync(default));
        Assert.Equal("Expired", await expiring.Database.ScalarAsync<string>("SELECT state FROM orders.transport_applications WHERE id=$1", due.Id));
        Assert.Equal(2L, await expiring.Database.ScalarAsync<long>("SELECT count(*) FROM orders.application_history WHERE application_id=$1", due.Id));
    }

    [PostgresTheory]
    [InlineData("price")]
    [InlineData("vehicle")]
    [InlineData("account")]
    public async Task ChangedConditionsCannotCreateAnOrder(string change)
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var item = (await scenario.Submit(scenario.First)).Application!;
        if (change == "price") await scenario.Seed(scenario.Cargo.Id, scenario.Cargo with { Version = 2, OfferPrice = new(2000m, "RUB") });
        if (change == "vehicle")
        {
            var vehicle = await scenario.Read<VehicleSpecSnapshot>(scenario.First.Terms.VehicleId);
            await scenario.Seed(vehicle.Id, vehicle with { Version = 2, MaxPayloadKg = 2000 });
        }
        if (change == "account")
            await scenario.Seed(scenario.First.Terms.DriverId, new ActorSnapshot(scenario.First.Terms.DriverId, 2, false, true, [BusinessRole.Driver]));
        var result = await Attempt(() => scenario.Approve(item.Id));
        Assert.NotNull(result.Error);
        Assert.Null(result.Order);
        Assert.Equal(0L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM orders.orders WHERE cargo_id=$1", scenario.Cargo.Id));
    }

    [PostgresFact]
    public async Task SubmissionRejectsExpiredRecommendationStaleInputsAndMissingEligibility()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var original = scenario.First;
        scenario.Recommendations[original.Id] = original with { ValidUntil = DateTimeOffset.UtcNow.AddSeconds(-1) };
        Assert.Equal(ErrorCodes.Expired, (await Attempt(() => scenario.Submit(original))).Error!.Code);
        scenario.Recommendations[original.Id] = original with { Inputs = original.Inputs with { TripVersion = 2 } };
        Assert.Equal(ErrorCodes.StaleVersion, (await Attempt(() => scenario.Submit(original))).Error!.Code);
        scenario.Recommendations[original.Id] = original;
        await scenario.Database.ScalarAsync<object>("DELETE FROM public.test_inputs WHERE id=$1", scenario.DocumentKeys[original.Terms.VehicleId]);
        Assert.Equal(ErrorCodes.Forbidden, (await Attempt(() => scenario.Submit(original))).Error!.Code);
        Assert.Equal(0L, await scenario.Database.ScalarAsync<long>("SELECT count(*) FROM orders.transport_applications WHERE cargo_id=$1", scenario.Cargo.Id));
    }

    [PostgresFact]
    public async Task PendingUniquenessCoversTripAcrossCargoAndDriverAcrossTrips()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        await scenario.Submit(scenario.First);
        var original = scenario.First;
        var anotherCargo = scenario.Cargo with { Id = Guid.NewGuid() };
        await scenario.Seed(anotherCargo.Id, anotherCargo);
        var sameTrip = original with { Id = Guid.NewGuid(), Terms = original.Terms with { CargoId = anotherCargo.Id } };
        scenario.Recommendations[sameTrip.Id] = sameTrip;
        Assert.Equal(ErrorCodes.StateConflict, (await Attempt(() => scenario.Submit(sameTrip))).Error!.Code);
        var trip = await scenario.Read<TripSnapshot>(original.Terms.TripId);
        var anotherTrip = trip with { Id = Guid.NewGuid() };
        await scenario.Seed(anotherTrip.Id, anotherTrip);
        var samePair = original with { Id = Guid.NewGuid(), Terms = original.Terms with { TripId = anotherTrip.Id } };
        scenario.Recommendations[samePair.Id] = samePair;
        Assert.Equal(ErrorCodes.StateConflict, (await Attempt(() => scenario.Submit(samePair))).Error!.Code);
    }

    [PostgresFact]
    public async Task OutsiderCannotReadApproveOrListIncomingApplications()
    {
        await using var scenario = await Scenario.CreateAsync(fixture);
        var application = (await scenario.Submit(scenario.First)).Application!;
        var outsider = Guid.NewGuid();
        await scenario.Seed(outsider, new ActorSnapshot(outsider, 1, true, true, [BusinessRole.Shipper, BusinessRole.Driver]));
        Assert.Equal(ErrorCodes.NotFound, (await Attempt(() => scenario.Approve(application.Id, actor: outsider))).Error!.Code);
        await Assert.ThrowsAsync<ContractFailure>(() => scenario.As(outsider, sp => sp.GetRequiredService<ApplicationQueries>().GetAsync(application.Id, default)));
        await Assert.ThrowsAsync<ContractFailure>(() => scenario.As(outsider, sp => sp.GetRequiredService<ApplicationQueries>().ListAsync(scenario.Cargo.Id, null, 50, default)));
        var own = await scenario.As(scenario.First.Terms.DriverId, sp => sp.GetRequiredService<ApplicationQueries>().ListAsync(null, null, 1, default));
        Assert.Single(own.Items);
    }

    private static async Task<OrdersReply> Attempt(Func<Task<OrdersReply>> action)
    {
        try { return await action(); }
        catch (ContractFailure failure) { return new(Error: failure.ToError()); }
    }
}
