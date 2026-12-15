using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Domain;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Orders.Application;

public sealed partial class ApplicationCommands(ICurrentActor current, IActorReader actors, ICargoReadService cargo,
    ICargoAssignmentPort assignments, IVehicleReadService vehicles, ITripSnapshotReader trips,
    ITripPlanPort plans, IDocumentReader documents, IRecommendationReader recommendations,
    IRecommendationRevalidator revalidator, IOrdersStore store, IOrdersScope scope,
    ApplicationMaintenance maintenance, OrdersEvents events, OrdersSettings settings, IOrdersFingerprint fingerprint,
    IPrimaryCargoCalculationReader primaryCalculations, IPrimaryCargoRevalidator primaryRevalidator,
    ITripAvailabilityReader availability, IInitialTripPort initialTrips)
{
    public async Task<OrdersReply> SubmitAsync(Guid recommendationId, OrdersRequest request, CancellationToken ct,
        bool acceptFinishChange = false)
    {
        await AuthorizeAsync(request.ActorId, BusinessRole.Driver, ReadMode.Snapshot, ct);
        if (await ReplayAsync(request, false, ct) is { } replay) return replay;
        var recommendation = await recommendations.GetAsync(recommendationId, request.ActorId, ct)
            ?? throw new ContractFailure(ErrorCodes.NotFound, recommendationId);
        var terms = recommendation.Terms;
        if (terms.DriverId != request.ActorId) throw new ContractFailure(ErrorCodes.NotFound, recommendationId);
        return await scope.ExecuteAsync(async token =>
        {
            if (await ReplayAsync(request, true, token) is { } repeated) return repeated;
            await LockActorsAsync(terms.DriverId, terms.ShipperId, token);
            var vehicle = await vehicles.GetAsync(terms.VehicleId, ReadMode.ForUpdate, token);
            var load = await cargo.GetAsync(terms.CargoId, ReadMode.ForUpdate, token);
            var trip = await trips.GetAsync(terms.TripId, ReadMode.ForUpdate, token);
            var pending = await store.LockSubmissionAsync(terms.CargoId, terms.TripId, token);
            var eligibility = await documents.GetEligibilityAsync(terms.DriverId, terms.VehicleId, ReadMode.ForUpdate, token);
            var now = await scope.UtcNowAsync(token);
            Validate(terms, load, trip, vehicle);
            if (eligibility is null) throw new ContractFailure(ErrorCodes.Forbidden);
            if (recommendation.ValidUntil <= now || load!.ExpiresAt <= now) throw new ContractFailure(ErrorCodes.Expired);
            if (!Versions(recommendation.Inputs, load!, trip!, vehicle!)) throw new ContractFailure(ErrorCodes.StaleVersion);
            if (!trip!.PreservesOriginalFinish(recommendation.ProposedRoute))
                throw new ContractFailure(ErrorCodes.StaleVersion, recommendationId);
            var previousFinish = trip!.CurrentRoute.Stops.LastOrDefault(s => s.Stop.Kind == StopKind.End)?.Stop.Visit.Place;
            var proposedFinish = recommendation.ProposedRoute.Stops.LastOrDefault(s => s.Stop.Kind == StopKind.End)?.Stop.Visit.Place;
            if ((previousFinish != proposedFinish || recommendation.FinishChange is not null) &&
                (!acceptFinishChange || previousFinish is null || proposedFinish is null ||
                    recommendation.FinishChange != new FinishChange(previousFinish, proposedFinish)))
                throw new ContractFailure(ErrorCodes.InvalidInput, recommendationId);
            foreach (var item in pending.Where(item => item.ExpiresAt <= now))
                await maintenance.FinishAsync(item, ApplicationState.Expired, ErrorCodes.Expired, request.ActorId, token);
            if (pending.Any(item => item.ExpiresAt > now && (item.TripId == terms.TripId ||
                item.Terms.DriverId == terms.DriverId && item.Terms.CargoId == terms.CargoId)))
            {
                // Commit expiry cleanup even when another live application prevents submission.
                return await CompleteAsync(request, new(Error: new(ErrorCodes.StateConflict)), token);
            }
            var created = TransportApplication.Submit(recommendation, eligibility, now, settings.ApplicationLifetime);
            await store.SaveAsync(created, null, request.ActorId, now, token);
            await events.ApplicationAsync(created, now, token);
            return await CompleteAsync(request, new(ApplicationView.From(created)), token);
        }, ct);
    }

    public async Task<OrdersReply> FinishAsync(Guid id, ApplicationState target, string? reason,
        Func<long, Error?> checkVersion, OrdersRequest request, CancellationToken ct)
    {
        if (target is not (ApplicationState.Withdrawn or ApplicationState.Rejected))
            throw new ContractFailure(ErrorCodes.InvalidInput);
        var role = target == ApplicationState.Withdrawn ? BusinessRole.Driver : BusinessRole.Shipper;
        await AuthorizeAsync(request.ActorId, role, ReadMode.Snapshot, ct);
        if (await ReplayAsync(request, false, ct) is { } replay) return replay;
        var hint = await OwnedAsync(id, request.ActorId, role, ct);
        return await scope.ExecuteAsync(async token =>
        {
            if (await ReplayAsync(request, true, token) is { } repeated) return repeated;
            await AuthorizeAsync(request.ActorId, role, ReadMode.ForUpdate, token);
            await cargo.GetAsync(hint.Terms.CargoId, ReadMode.ForUpdate, token);
            var item = await store.GetAsync(id, ReadMode.ForUpdate, token) ?? throw new ContractFailure(ErrorCodes.NotFound, id);
            CheckVersion(item, checkVersion);
            var next = await maintenance.FinishAsync(item, target, reason, request.ActorId, token);
            return await CompleteAsync(request, Reply(next), token);
        }, ct);
    }

    public async Task<OrdersReply> ApproveAsync(Guid id, Func<long, Error?> checkVersion,
        OrdersRequest request, CancellationToken ct)
    {
        await AuthorizeAsync(request.ActorId, BusinessRole.Shipper, ReadMode.Snapshot, ct);
        if (await ReplayAsync(request, false, ct) is { } replay) return replay;
        var hint = await OwnedAsync(id, request.ActorId, BusinessRole.Shipper, ct);
        if (hint.State != ApplicationState.Pending || checkVersion(hint.Version) is not null)
        {
            if (await ReplayAsync(request, false, ct) is { } completed) return completed;
            CheckVersion(hint, checkVersion);
            throw new ContractFailure(ErrorCodes.StateConflict, id);
        }
        if (hint.Primary is { } primary) return await ApprovePrimaryAsync(hint, primary, checkVersion, request, ct);
        var submitted = hint.Submitted!;
        var terms = submitted.Terms;
        var load = await cargo.GetAsync(terms.CargoId, ReadMode.Snapshot, ct);
        var vehicle = await vehicles.GetAsync(terms.VehicleId, ReadMode.Snapshot, ct);
        var trip = await trips.GetAsync(terms.TripId, ReadMode.Snapshot, ct);
        RecommendationSnapshot? calculated = null;
        string? refusal = null;
        try
        {
            Validate(terms, load, trip, vehicle);
            if (hint.ExpiresAt > await scope.UtcNowAsync(ct))
            {
                calculated = await revalidator.RecalculateAsync(submitted, load!, trip!, vehicle!, ct);
                if (calculated.Terms != terms) refusal = ErrorCodes.TermsChanged;
                // Validate the full plan hash independently; a matching terms hash alone cannot authorize a plan.
                var existing = trip!.CurrentRoute.Stops.Select(item => item.Stop.Id).ToHashSet();
                var inserted = calculated.ProposedRoute.Stops.Where(item =>
                    item.Stop.CargoId == terms.CargoId && !existing.Contains(item.Stop.Id))
                    .Select(item => item.Stop.Id).ToImmutableArray();
                if (fingerprint.Hash(TermsHashInput.Create(calculated, load!, trip, vehicle!, inserted)) != terms.TermsHash)
                    refusal = ErrorCodes.TermsChanged;
                if (!Versions(calculated.Inputs, load!, trip, vehicle!) ||
                    fingerprint.Hash(PlanHashInput.Create(calculated.Inputs, calculated.ProposedRoute, calculated.Packing, inserted)) != calculated.PlanHash)
                    throw new ContractFailure(ErrorCodes.StaleVersion, id);
            }
        }
        catch (ContractFailure failure) when (failure.Code is ErrorCodes.TermsChanged or ErrorCodes.ProvenInfeasible
            or ErrorCodes.NeedsManualReview or ErrorCodes.StateConflict ||
            submitted.FinishChange is not null && failure.Code == ErrorCodes.NoRoute)
        {
            refusal = failure.Code;
        }
        // No GIS, packing or other external computation takes place inside this transaction.
        return await scope.ExecuteAsync(async token =>
        {
            if (await ReplayAsync(request, true, token) is { } repeated) return repeated;
            await LockActorsAsync(terms.DriverId, terms.ShipperId, token);
            var lockedVehicle = await vehicles.GetAsync(terms.VehicleId, ReadMode.ForUpdate, token);
            var lockedCargo = await cargo.GetAsync(terms.CargoId, ReadMode.ForUpdate, token);
            var lockedTrip = await trips.GetAsync(terms.TripId, ReadMode.ForUpdate, token);
            var contenders = await store.LockCargoAsync(terms.CargoId, token);
            var selected = contenders.SingleOrDefault(item => item.Id == id)
                ?? await store.GetAsync(id, ReadMode.ForUpdate, token)
                ?? throw new ContractFailure(ErrorCodes.NotFound, id);
            CheckVersion(selected, checkVersion);
            if (selected.State != ApplicationState.Pending) throw new ContractFailure(ErrorCodes.StateConflict, id);
            var eligibility = await documents.GetEligibilityAsync(terms.DriverId, terms.VehicleId, ReadMode.ForUpdate, token);
            var now = await scope.UtcNowAsync(token);
            if (now >= selected.ExpiresAt)
                return await CompleteAsync(request, Reply(await maintenance.FinishAsync(selected,
                    ApplicationState.Expired, ErrorCodes.Expired, request.ActorId, token)), token);
            if (lockedCargo?.Version != load?.Version || lockedVehicle?.Version != vehicle?.Version || lockedTrip?.Version != trip?.Version)
                throw new ContractFailure(ErrorCodes.StaleVersion, id);
            string? terminal = refusal;
            try { Validate(terms, lockedCargo, lockedTrip, lockedVehicle); }
            catch (ContractFailure failure) { terminal = failure.Code; }
            if (eligibility is null || eligibility != selected.Eligibility) terminal = "EligibilityChanged";
            if (lockedCargo is null || lockedCargo.ExpiresAt <= now) terminal = "CargoUnavailable";
            if (terminal is not null)
                return await CompleteAsync(request, Reply(await maintenance.FinishAsync(selected,
                    ApplicationState.Invalidated, terminal, request.ActorId, token)), token);
            if (calculated is null) throw new ContractFailure(ErrorCodes.StaleVersion, id);
            var orderId = Guid.CreateVersion7();
            // Use one timestamp for the decision and the domain transitions; no subsequent clock read can
            // turn an already approved application into Expired halfway through assignment.
            var approved = TransportApplication.Finish(selected, ApplicationState.Approved, now, orderId: orderId);
            var order = Order.Confirm(orderId, approved, now);
            await store.InsertOrderAsync(order, request.ActorId, token);
            await assignments.AssignAsync(terms.CargoId, lockedCargo!.Version, orderId, token);
            await plans.ApplyAssignmentAsync(new(terms.TripId, lockedTrip!.Version, orderId, terms.CargoId,
                lockedVehicle!.Version, calculated.ProposedRoute, calculated.Packing, calculated.PlanHash), lockedCargo, token);
            return await CompleteApprovalAsync(selected, approved, order, contenders, request, now, token);
        }, ct);
    }

    private async Task<ActorSnapshot?> LockActorsAsync(Guid driverId, Guid shipperId, CancellationToken ct,
        bool requireDriver = true)
    {
        ActorSnapshot? driver = null;
        foreach (var id in new[] { driverId, shipperId }.Distinct().OrderBy(id => id))
        {
            var actor = await actors.GetAsync(id, ReadMode.ForUpdate, ct);
            if (id == driverId)
            {
                if (requireDriver) RequireActor(actor, BusinessRole.Driver);
                driver = actor;
            }
            if (id == shipperId) RequireActor(actor, BusinessRole.Shipper);
        }
        return driver;
    }

    private async Task<OrdersReply> CompleteApprovalAsync(ApplicationRecord selected, ApplicationRecord approved,
        OrderRecord order, ImmutableArray<ApplicationRecord> contenders, OrdersRequest request, DateTimeOffset now,
        CancellationToken ct)
    {
        await store.SaveAsync(approved, selected.Version, request.ActorId, now, ct);
        await events.ApplicationAsync(approved, now, ct);
        foreach (var other in contenders.Where(item => item.Id != selected.Id && item.State == ApplicationState.Pending))
            await maintenance.FinishAsync(other, ApplicationState.Invalidated, "AnotherApplicationApproved", request.ActorId, ct);
        await events.ConfirmedAsync(order, ct);
        return await CompleteAsync(request, new(ApplicationView.From(approved), order.Access()), ct);
    }

    internal async Task AuthorizeAsync(Guid actorId, BusinessRole role, ReadMode mode, CancellationToken ct)
    {
        if (current.UserId is null) throw new ContractFailure(ErrorCodes.Unauthorized);
        if (current.UserId != actorId) throw new ContractFailure(ErrorCodes.Forbidden);
        RequireActor(await actors.GetAsync(actorId, mode, ct), role);
    }

    private static void RequireActor(ActorSnapshot? actor, BusinessRole role)
    {
        if (actor is null || !actor.Enabled) throw new ContractFailure(ErrorCodes.AccountSuspended);
        if (!actor.EmailConfirmed) throw new ContractFailure(ErrorCodes.EmailNotConfirmed);
        if (!actor.Roles.Contains(role)) throw new ContractFailure(ErrorCodes.Forbidden);
    }

    private async Task<ApplicationRecord> OwnedAsync(Guid id, Guid actor, BusinessRole role, CancellationToken ct)
    {
        var item = await store.GetAsync(id, ReadMode.Snapshot, ct);
        if (item is null || (role == BusinessRole.Driver ? item.Terms.DriverId : item.Terms.ShipperId) != actor)
            throw new ContractFailure(ErrorCodes.NotFound, id);
        return item;
    }

    private static void Validate(OfferTerms terms, CargoSnapshot? load, TripSnapshot? trip, VehicleSpecSnapshot? vehicle)
    {
        if (load is null || trip is null || vehicle is null || load.State != CargoState.Published ||
            trip.State is not (TripState.Planned or TripState.Active) || !vehicle.Active ||
            trip.DriverId != terms.DriverId || vehicle.DriverId != terms.DriverId || trip.VehicleId != terms.VehicleId ||
            load.ShipperId != terms.ShipperId || load.OfferPrice != terms.Price)
            throw new ContractFailure(ErrorCodes.StateConflict);
    }

    private static bool Versions(Inputs inputs, CargoSnapshot cargo, TripSnapshot trip, VehicleSpecSnapshot vehicle) =>
        inputs.CargoVersion == cargo.Version && inputs.TripVersion == trip.Version && inputs.VehicleVersion == vehicle.Version;

    private static void CheckVersion(ApplicationRecord item, Func<long, Error?> check)
    {
        if (check(item.Version) is { } error) throw new ContractFailure(error.Code, item.Id);
    }

    private async Task<OrdersReply?> ReplayAsync(OrdersRequest key, bool reserve, CancellationToken ct)
    {
        var replay = reserve ? await scope.ReserveAsync(key, ct) : await scope.FindAsync(key, ct);
        if (replay is null) return null;
        if (reserve)
            RequireActor(await actors.GetAsync(key.ActorId, ReadMode.ForUpdate, ct),
                key.Operation is "application.submit" or "application.withdraw" ? BusinessRole.Driver : BusinessRole.Shipper);
        if (replay.Hash != key.Hash || replay.Response is null) throw new ContractFailure(ErrorCodes.StateConflict);
        return replay.Response;
    }

    private async Task<OrdersReply> CompleteAsync(OrdersRequest key, OrdersReply reply, CancellationToken ct)
    {
        await scope.CompleteAsync(key, reply, ct);
        return reply;
    }

    private static OrdersReply Reply(ApplicationRecord item) => new(ApplicationView.From(item), Error:
        item.State == ApplicationState.Expired ? new(ErrorCodes.Expired, item.Id) :
        item.State == ApplicationState.Invalidated ? new(ErrorCodes.TermsChanged, item.Id) : null);
}
