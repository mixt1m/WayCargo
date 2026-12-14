using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;

namespace WayCargo.Orders.Application;

public sealed partial class ApplicationCommands
{
    public async Task<OrdersReply> SubmitPrimaryAsync(Guid calculationId, OrdersRequest request, CancellationToken ct)
    {
        await AuthorizeAsync(request.ActorId, BusinessRole.Driver, ReadMode.Snapshot, ct);
        if (await ReplayAsync(request, false, ct) is { } replay) return replay;
        PrimaryCargoCalculation calculation;
        try { calculation = await primaryCalculations.GetCurrentAsync(request.ActorId, calculationId, ct); }
        catch (ContractFailure)
        {
            if (await ReplayAsync(request, false, ct) is { } completed) return completed;
            throw;
        }
        var terms = calculation.Terms;
        if (calculation.Id != calculationId || terms.DriverId != request.ActorId)
            throw new ContractFailure(ErrorCodes.NotFound, calculationId);
        CheckPlanHash(calculation);

        return await scope.ExecuteAsync(async token =>
        {
            if (await ReplayAsync(request, true, token) is { } repeated) return repeated;
            var driver = await LockActorsAsync(terms.DriverId, terms.ShipperId, token);
            var vehicle = await vehicles.GetAsync(terms.VehicleId, ReadMode.ForUpdate, token);
            var load = await cargo.GetAsync(terms.CargoId, ReadMode.ForUpdate, token);
            await RequireAvailableAsync(calculation, token);
            var pending = await store.LockCargoAsync(terms.CargoId, token);
            var eligibility = await documents.GetEligibilityAsync(terms.DriverId, terms.VehicleId, ReadMode.ForUpdate, token);
            var now = await scope.UtcNowAsync(token);
            if (calculation.ValidUntil <= now) throw new ContractFailure(ErrorCodes.Expired, calculation.Id);
            CheckPrimaryInputs(calculation, driver, vehicle, load, eligibility, now);
            foreach (var item in pending.Where(item => item.ExpiresAt <= now))
                await maintenance.FinishAsync(item, ApplicationState.Expired, ErrorCodes.Expired, request.ActorId, token);
            if (pending.Any(item => item.ExpiresAt > now && item.Terms.DriverId == request.ActorId))
                return await CompleteAsync(request, new(Error: new(ErrorCodes.StateConflict)), token);

            var created = TransportApplication.Submit(calculation, eligibility!, now, settings.ApplicationLifetime, load!.ExpiresAt);
            await store.SaveAsync(created, null, request.ActorId, now, token);
            await events.ApplicationAsync(created, now, token);
            return await CompleteAsync(request, new(ApplicationView.From(created)), token);
        }, ct);
    }

    private async Task<OrdersReply> ApprovePrimaryAsync(ApplicationRecord hint, PrimaryCargoCalculation submitted,
        Func<long, Error?> checkVersion, OrdersRequest request, CancellationToken ct)
    {
        var terms = submitted.Terms;
        PrimaryCargoCalculation? calculated = null;
        string? refusal = null;
        try
        {
            if (hint.ExpiresAt > await scope.UtcNowAsync(ct))
            {
                calculated = await primaryRevalidator.RecalculateAsync(submitted, ct);
                CheckPlanHash(calculated);
                if (calculated.Id != submitted.Id || calculated.Terms != terms ||
                    fingerprint.Hash(calculated.Request) != fingerprint.Hash(submitted.Request) ||
                    !calculated.ProposedRoute.Stops.Select(stop => stop.Stop.Id)
                        .SequenceEqual(submitted.ProposedRoute.Stops.Select(stop => stop.Stop.Id)))
                    refusal = ErrorCodes.TermsChanged;
            }
        }
        catch (ContractFailure failure) when (failure.Code is ErrorCodes.TermsChanged or ErrorCodes.StaleVersion or
            ErrorCodes.ProvenInfeasible or ErrorCodes.NeedsManualReview or ErrorCodes.NoRoute or ErrorCodes.Expired or
            ErrorCodes.NotFound or ErrorCodes.Forbidden or ErrorCodes.StateConflict or ErrorCodes.AccountSuspended or
            ErrorCodes.EmailNotConfirmed or ErrorCodes.VehicleBusy or ErrorCodes.DriverBusy)
        {
            refusal = failure.Code;
        }
        catch (ContractFailure)
        {
            // A retry can see a committed approval after its initial lookup, even if revalidation fails.
            if (await ReplayAsync(request, false, ct) is { } completed) return completed;
            throw;
        }

        return await scope.ExecuteAsync(async token =>
        {
            if (await ReplayAsync(request, true, token) is { } repeated) return repeated;
            var driver = await LockActorsAsync(terms.DriverId, terms.ShipperId, token, requireDriver: false);
            var vehicle = await vehicles.GetAsync(terms.VehicleId, ReadMode.ForUpdate, token);
            var load = await cargo.GetAsync(terms.CargoId, ReadMode.ForUpdate, token);
            var busy = await availability.GetAsync(terms.DriverId, terms.VehicleId,
                new(submitted.Request.Departure, submitted.Request.LatestEnd), token);
            var contenders = await store.LockCargoAsync(terms.CargoId, token);
            var selected = contenders.SingleOrDefault(item => item.Id == hint.Id)
                ?? await store.GetAsync(hint.Id, ReadMode.ForUpdate, token)
                ?? throw new ContractFailure(ErrorCodes.NotFound, hint.Id);
            CheckVersion(selected, checkVersion);
            if (selected.State != ApplicationState.Pending) throw new ContractFailure(ErrorCodes.StateConflict, hint.Id);
            var eligibility = await documents.GetEligibilityAsync(terms.DriverId, terms.VehicleId, ReadMode.ForUpdate, token);
            var now = await scope.UtcNowAsync(token);
            if (now >= selected.ExpiresAt)
                return await CompleteAsync(request, Reply(await maintenance.FinishAsync(selected,
                    ApplicationState.Expired, ErrorCodes.Expired, request.ActorId, token)), token);

            if (busy.VehicleBusy || busy.DriverBusy)
                throw new ContractFailure(busy.VehicleBusy ? ErrorCodes.VehicleBusy : ErrorCodes.DriverBusy, terms.VehicleId);
            if (refusal is ErrorCodes.VehicleBusy or ErrorCodes.DriverBusy)
                throw new ContractFailure(refusal, terms.VehicleId);

            string? terminal = refusal;
            try { CheckPrimaryInputs(calculated ?? submitted, driver, vehicle, load, eligibility, now); }
            catch (ContractFailure failure) { terminal = failure.Code; }
            if (terminal is not null)
                return await CompleteAsync(request, Reply(await maintenance.FinishAsync(selected,
                    ApplicationState.Invalidated, terminal, request.ActorId, token)), token);
            if (calculated is null) throw new ContractFailure(ErrorCodes.StaleVersion, hint.Id);

            var orderId = Guid.CreateVersion7();
            var tripId = Guid.CreateVersion7();
            var approved = TransportApplication.Finish(selected, ApplicationState.Approved, now,
                orderId: orderId, createdTripId: tripId);
            var order = Order.Confirm(orderId, approved, now);
            await store.InsertOrderAsync(order, request.ActorId, token);
            await assignments.AssignAsync(terms.CargoId, load!.Version, orderId, token);
            await initialTrips.CreateAsync(new(tripId, orderId, terms.DriverId, terms.VehicleId, vehicle!.Version,
                calculated.Request.Origin, calculated.Request.Departure, calculated.Request.LatestEnd,
                calculated.Request.Unavailable, calculated.Request.Costs, calculated.ProposedRoute, calculated.Packing,
                calculated.Request.SearchSettings),
                load, token);
            return await CompleteApprovalAsync(selected, approved, order, contenders, request, now, token);
        }, ct);
    }

    private async Task RequireAvailableAsync(PrimaryCargoCalculation calculation, CancellationToken ct)
    {
        var terms = calculation.Terms;
        var busy = await availability.GetAsync(terms.DriverId, terms.VehicleId,
            new(calculation.Request.Departure, calculation.Request.LatestEnd), ct);
        if (busy.VehicleBusy || busy.DriverBusy)
            throw new ContractFailure(busy.VehicleBusy ? ErrorCodes.VehicleBusy : ErrorCodes.DriverBusy, terms.VehicleId);
    }

    private static void CheckPrimaryInputs(PrimaryCargoCalculation calculation, ActorSnapshot? driver,
        VehicleSpecSnapshot? vehicle, CargoSnapshot? load, DocumentEligibility? eligibility, DateTimeOffset now)
    {
        var terms = calculation.Terms;
        var inputs = calculation.Inputs;
        RequireActor(driver, BusinessRole.Driver);
        if (load is not { State: CargoState.Published } || load.Id != terms.CargoId ||
            load.ShipperId != terms.ShipperId || load.OfferPrice != terms.Price ||
            vehicle is not { Active: true } || vehicle.Id != terms.VehicleId || vehicle.DriverId != terms.DriverId)
            throw new ContractFailure(ErrorCodes.StateConflict, calculation.Id);
        if (load.ExpiresAt <= now || calculation.Request.Departure < now)
            throw new ContractFailure(ErrorCodes.Expired, calculation.Id);
        if (eligibility is null) throw new ContractFailure(ErrorCodes.Forbidden, calculation.Id);
        if (load.Version != inputs.CargoVersion || vehicle.Version != inputs.VehicleVersion ||
            driver!.Version != inputs.DriverVersion ||
            eligibility.DriverDocumentId != inputs.DriverDocumentId || eligibility.DriverDocumentVersion != inputs.DriverDocumentVersion ||
            eligibility.VehicleDocumentId != inputs.VehicleDocumentId || eligibility.VehicleDocumentVersion != inputs.VehicleDocumentVersion)
            throw new ContractFailure(ErrorCodes.StaleVersion, calculation.Id);
    }

    private void CheckPlanHash(PrimaryCargoCalculation calculation)
    {
        var hash = fingerprint.Hash(new PrimaryCargoPlanHashInput("PrimaryCargoPlan.v1",
            calculation.Inputs, calculation.ProposedRoute, calculation.Packing));
        if (hash != calculation.PlanHash) throw new ContractFailure(ErrorCodes.TermsChanged, calculation.Id);
    }
}
