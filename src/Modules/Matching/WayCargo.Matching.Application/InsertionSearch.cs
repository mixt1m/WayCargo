using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Matching.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Matching.Application;

public interface IMatchingFingerprint
{
    string Sha256<T>(T value);
}

public sealed record SearchLimits(int FinalVariants = 8, int PackingExpansions = 100_000, int MatrixCells = 100,
    int RecommendationTtlSeconds = 900, int MaxRoutingStops = 50);

public sealed record PassBudget(int Candidates = 1000, int BatchSize = 200, int DeadlineSeconds = 30);

public sealed record ActiveRouteComparison(ImmutableArray<ImmutableArray<Point>> Baseline,
    ImmutableArray<ImmutableArray<Point>> Proposal, ImmutableArray<Point> Stops);

public sealed class InsertionSearch(IRoutingProvider routing, ILoadFeasibilityStrategy solver,
    ILoadPlanVerifier verifier, IMatchingFingerprint fingerprint, TimeProvider clock, SearchLimits limits)
    : IRecommendationRevalidator
{
    public const string VariantBudget = "VariantBudget";
    public const string PackingBudget = "PackingBudget";
    public const string RouteStopLimit = "RouteStopLimit";

    public SearchLimits Limits => limits;
    private sealed record Baseline(Guid TripId, long TripVersion, long VehicleVersion, RouteResult Route);
    private Baseline? activeBaseline;

    public async Task<RecommendationSnapshot> RecalculateAsync(RecommendationSnapshot submitted, CargoSnapshot cargo,
        TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct)
    {
        if (submitted.Terms.TripId != trip.Id || submitted.Terms.CargoId != cargo.Id ||
            submitted.Terms.VehicleId != vehicle.Id || submitted.Terms.DriverId != trip.DriverId ||
            submitted.Terms.ShipperId != cargo.ShipperId)
            throw new ContractFailure(ErrorCodes.StateConflict);

        var inserted = submitted.ProposedRoute.Stops.Where(s => s.Stop.CargoId == cargo.Id).ToArray();
        if (inserted.Length != 2 || inserted[0].Stop.Kind != StopKind.Pickup || inserted[1].Stop.Kind != StopKind.Delivery)
            throw new ContractFailure(ErrorCodes.StateConflict);
        var (result, _, _) = await ComputeCoreAsync(submitted.JobId, submitted.Id, inserted[0].Stop.Id, inserted[1].Stop.Id,
            cargo, trip, vehicle, submitted, ct);
        return result;
    }

    public async Task<RecommendationSnapshot> ComputeAsync(Guid? jobId, Guid recommendationId, Guid pickupId,
        Guid deliveryId, CargoSnapshot cargo, TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct) =>
        (await ComputeWithComparisonAsync(jobId, recommendationId, pickupId, deliveryId, cargo, trip, vehicle, ct)).Snapshot;

    public async Task<(RecommendationSnapshot Snapshot, ActiveRouteComparison? ActiveRoutes)> ComputeWithComparisonAsync(
        Guid? jobId, Guid recommendationId, Guid pickupId,
        Guid deliveryId, CargoSnapshot cargo, TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct)
    {
        var (snapshot, comparison, _) = await ComputeCoreAsync(jobId, recommendationId, pickupId, deliveryId, cargo, trip, vehicle, null, ct);
        return (snapshot, comparison);
    }

    public Task<(RecommendationSnapshot Snapshot, ActiveRouteComparison? ActiveRoutes, string? IncompleteReason)> ComputeCandidateAsync(
        Guid jobId, Guid recommendationId, Guid pickupId, Guid deliveryId, CargoSnapshot cargo, TripSnapshot trip,
        VehicleSpecSnapshot vehicle, CancellationToken ct) =>
        ComputeCoreAsync(jobId, recommendationId, pickupId, deliveryId, cargo, trip, vehicle, null, ct);

    private async Task<(RecommendationSnapshot Snapshot, ActiveRouteComparison? ActiveRoutes, string? IncompleteReason)> ComputeCoreAsync(
        Guid? jobId, Guid recommendationId, Guid pickupId, Guid deliveryId, CargoSnapshot cargo,
        TripSnapshot trip, VehicleSpecSnapshot vehicle, RecommendationSnapshot? submitted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!vehicle.Active || vehicle.Id != trip.VehicleId || vehicle.DriverId != trip.DriverId ||
            trip.State is not (TripState.Active or TripState.Planned) || cargo.State != CargoState.Published ||
            trip.Commitments.Any(c => c.Id == cargo.Id) || cargo.OfferPrice.Currency != "RUB")
            throw new ContractFailure(ErrorCodes.StateConflict);
        if (cargo.ExpiresAt <= clock.GetUtcNow()) throw new ContractFailure(ErrorCodes.Expired);
        decimal volume = CargoFit.Check(cargo, vehicle);
        if (cargo.Pickup.Window.End < trip.StartForCalculation || cargo.Delivery.Window.Start > trip.LatestEnd)
            throw new ContractFailure(ErrorCodes.NoRoute);

        var current = trip.CurrentRoute;
        if (submitted is not null && !trip.PreservesOriginalFinish(submitted.ProposedRoute))
            throw new ContractFailure(ErrorCodes.TermsChanged);
        var target = trip.FlexibleFinish is not null || submitted?.FinishChange is not null ||
            trip.RequiresOriginalFinish(current.Stops[^1].Stop.Visit.Place.Location) ? submitted : null;
        bool? requireFinishChange = submitted is null ? null : submitted.FinishChange is not null;
        var completed = current.Stops.TakeWhile(s => s.Stop.State == StopState.Completed).Count();
        var remaining = current.Stops.Skip(completed).Select(s => s.Stop).ToImmutableArray();
        if (remaining.IsEmpty) throw new ContractFailure(ErrorCodes.NoRoute);
        bool active = trip.State == TripState.Active && (completed > 0 ||
            trip.OriginForCalculation != remaining[0].Visit.Place.Location);
        if (active)
        {
            var origin = new Visit(new(trip.OriginForCalculation, "", "UTC"),
                new(trip.StartForCalculation, trip.LatestEnd), 0);
            remaining = remaining.Insert(0, new(Guid.Empty, StopKind.Start, StopState.Pending, null, null, origin, null));
        }
        if (current.Stops.Length > 48 || remaining.Length + 2 > limits.MaxRoutingStops)
            throw new ContractFailure(ErrorCodes.NotFoundWithinBudget, reason: RouteStopLimit);
        var freezeFrom = trip.StartForCalculation;
        var nowAtStart = clock.GetUtcNow();
        var original = trip.OriginalFinish;
        var end = remaining[^1];
        bool restore = original is not null && original.Visit.Place.Location != end.Visit.Place.Location &&
            !current.Stops.Any(item => item.Stop.Id == original.Id);
        if ((trip.FlexibleFinish is not null && requireFinishChange != false || restore ||
                trip.RequiresOriginalFinish(end.Visit.Place.Location)) &&
            trip.State == TripState.Active && nowAtStart > freezeFrom)
            freezeFrom = nowAtStart;
        var frozenUntil = freezeFrom.AddSeconds(trip.FrozenHorizonSeconds);
        int frozen = current.Stops.TakeWhile(s => s.Stop.State != StopState.Pending || s.Arrival <= frozenUntil).Count();
        int first = Math.Max(1, Math.Max(1, frozen) - completed + (active ? 1 : 0));
        if (first >= remaining.Length) throw new ContractFailure(ErrorCodes.NoRoute);
        if (!current.Capacity.Skip(completed + first - 1 - (active ? 1 : 0)).Any(leg =>
            leg.RemainingKg >= cargo.TotalMassKg && leg.RemainingM3 >= cargo.TotalVolumeM3))
            throw new ContractFailure(ErrorCodes.ProvenInfeasible);
        var profile = new TruckProfile(vehicle.Exterior, vehicle.MaxGrossKg, vehicle.Version.ToString(CultureInfo.InvariantCulture));
        var baseRoute = current.Route;
        if (active)
        {
            var cached = activeBaseline;
            if (cached?.TripId == trip.Id && cached.TripVersion == trip.Version && cached.VehicleVersion == vehicle.Version)
                baseRoute = cached.Route;
            else
            {
                baseRoute = await RouteAsync(remaining);
                activeBaseline = new(trip.Id, trip.Version, vehicle.Version, baseRoute);
            }
        }
        var baseline = Schedule(remaining, baseRoute.Legs, trip);
        if (baseline.IsEmpty) throw new ContractFailure(ErrorCodes.NoRoute);
        bool isRemaining = trip.State == TripState.Active;
        var baselineMetrics = StopSchedule.Measure(baseline, baseRoute, trip.StartForCalculation, isRemaining);
        // Historical offers used provider totals and the directly truncated difference of finish times.
        bool legacyTerms = submitted is { Time: null };
        Stop pickup = new(pickupId, StopKind.Pickup, StopState.Pending, cargo.Id, null, cargo.Pickup, null);
        Stop delivery = new(deliveryId, StopKind.Delivery, StopState.Pending, cargo.Id, null, cargo.Delivery, null);
        var finish = trip.FlexibleFinish;
        bool addOriginal = original is not null && !current.Stops.Any(item => item.Stop.Id == original.Id) &&
            (restore || finish is not null && requireFinishChange != false);
        bool roomForOriginal = remaining.Length + 3 <= limits.MaxRoutingStops && current.Stops.Length + 3 <= 50;
        if (restore && !roomForOriginal)
            throw new ContractFailure(ErrorCodes.NotFoundWithinBudget, reason: RouteStopLimit);
        if (restore && (frozen == current.Stops.Length || end.State != StopState.Pending))
            throw new ContractFailure(ErrorCodes.NoRoute);
        var extended = addOriginal && roomForOriginal
            ? remaining.Insert(remaining.Length - 1, original!) : remaining;
        var keptStops = restore ? extended : remaining;
        var movedStops = addOriginal ? extended : remaining;
        var matrixStart = Stopwatch.GetTimestamp();
        Dictionary<(Guid, Guid), Leg?> estimates;
        try
        {
            estimates = await EstimateArcsAsync(remaining, pickup, delivery, profile,
                extended == remaining ? null : original, restore, ct);
        }
        finally { MatchingMetrics.RecordStage("matrix", matrixStart); }
        for (int i = 1; i < remaining.Length; i++)
            estimates[(remaining[i - 1].Id, remaining[i].Id)] = baseRoute.Legs[i - 1];
        if (extended != remaining && !restore)
        {
            estimates[(remaining[^2].Id, original!.Id)] = baseRoute.Legs[^1];
            estimates[(original.Id, end.Id)] = new(0, 0);
        }

        var candidates = new List<(long Duration, long Meters, int Pickup, int Delivery, bool MoveFinish)>();
        bool physicalOnly = true;
        bool estimatedNoRoute = false;
        bool canMove = finish is not null && requireFinishChange != false && (!addOriginal || roomForOriginal);
        if (keptStops == movedStops)
            Search(keptStops, requireFinishChange != true, canMove);
        else
        {
            if (requireFinishChange != true) Search(keptStops, true, false);
            if (canMove) Search(movedStops, false, true);
        }

        void Search(ImmutableArray<Stop> basis, bool keep, bool move)
        {
            for (int i = first; i < basis.Length; i++)
            {
                for (int j = i + 1; j <= basis.Length; j++)
                {
                    ct.ThrowIfCancellationRequested();
                    // The unladen original waypoint splits the final baseline capacity leg.
                    var existing = current.Capacity[completed + Math.Min(j - 2, remaining.Length - 2) - (active ? 1 : 0)];
                    if (cargo.TotalMassKg > existing.RemainingKg || cargo.TotalVolumeM3 > existing.RemainingM3)
                        break;

                    physicalOnly = false;
                    var finalOperation = j == basis.Length ? delivery : basis[^2];
                    bool canExtend = move && finish!.Allows(end, finalOperation, original is not null);
                    if (!keep && !canExtend) continue;
                    var stops = basis.Insert(i, pickup).Insert(j, delivery);
                    var arcs = stops.Zip(stops.Skip(1), (a, b) => estimates[(a.Id, b.Id)]).ToImmutableArray();
                    if (keep) Consider(stops, arcs, false, i, j);
                    if (canExtend) Consider(MoveFinish(stops), arcs.SetItem(arcs.Length - 1, new(0, 0)), true, i, j);
                }
            }
        }

        void Consider(ImmutableArray<Stop> items, ImmutableArray<Leg?> arcs, bool move, int i, int j)
        {
            if (target is not null &&
                !current.Stops.Take(completed).Select(s => s.Stop.Id).Concat(items.Skip(active ? 1 : 0).Select(s => s.Id))
                    .SequenceEqual(target.ProposedRoute.Stops.Select(s => s.Stop.Id)))
                return;
            if (arcs.Any(leg => leg is null)) { estimatedNoRoute = true; return; }
            var legs = arcs.Select(leg => leg!).ToImmutableArray();
            var timed = Schedule(items, legs, trip, includeTiming: false);
            if (!timed.IsEmpty && (!move || trip.State != TripState.Active || timed[i].Arrival > frozenUntil))
                candidates.Add(((long)(timed[^1].Departure - baseline[^1].Departure).TotalSeconds,
                    legs.Sum(l => l.DistanceMeters), i, j, move));
            else estimatedNoRoute = true;
        }

        candidates.Sort();
        var catalog = trip.Commitments.Add(cargo).ToDictionary(c => c.Id);
        string failure = physicalOnly ? ErrorCodes.ProvenInfeasible : ErrorCodes.NoRoute;
        bool uncertain = false;
        bool manual = false;
        bool nonPhysical = estimatedNoRoute;
        var ranked = candidates.GroupBy(item => item.MoveFinish).Select(group => group.First()).ToArray();
        // Give each finish a road check before spending the rest of the same budget on alternatives.
        var selected = ranked.OrderBy(item => item.MoveFinish).Concat(candidates.Except(ranked)).Take(limits.FinalVariants);
        RecommendationSnapshot? bestKept = null;
        RecommendationSnapshot? bestMoved = null;
        ActiveRouteComparison? keptRoutes = null;
        ActiveRouteComparison? movedRoutes = null;
        foreach (var candidate in selected)
        {
            ct.ThrowIfCancellationRequested();
            var basis = candidate.MoveFinish ? movedStops : keptStops;
            var stops = basis.Insert(candidate.Pickup, pickup).Insert(candidate.Delivery, delivery);
            if (candidate.MoveFinish) stops = MoveFinish(stops);
            var all = current.Stops.Take(completed).Select(s => s.Stop).Concat(stops.Skip(active ? 1 : 0)).ToImmutableArray();
            var capacity = Capacity(all, catalog, vehicle.MaxPayloadKg, volume);
            if (capacity.IsDefault) { failure = ErrorCodes.ProvenInfeasible; continue; }

            var moves = stops.Where(s => s.CargoId.HasValue && s.State is StopState.Pending or StopState.Arrived)
                .SelectMany(s => LoadingOrder.AtStop(s.Id, s.CargoId!.Value,
                    s.Kind == StopKind.Pickup ? LoadOperation.Pickup : LoadOperation.Delivery,
                    catalog[s.CargoId.Value].Pieces)).ToImmutableArray();
            var relevant = moves.Select(m => m.PieceId).Concat(trip.Onboard.Select(p => p.PieceId)).ToHashSet();
            PackingInput input = new(vehicle, [.. catalog.Values.SelectMany(c => c.Pieces).Where(p => relevant.Contains(p.Id))],
                trip.Onboard, moves);
            var packingStart = Stopwatch.GetTimestamp();
            PackingResult result;
            try { result = solver.Solve(input, limits.PackingExpansions, ct); }
            finally { MatchingMetrics.RecordStage("packing", packingStart); }
            if (result.Status != PackingStatus.Feasible || result.Plan is not { } packing)
            {
                failure = result.Status == PackingStatus.Feasible ? ErrorCodes.NeedsManualReview : result.Status.ToString();
                manual |= result.Status is PackingStatus.NeedsManualReview or PackingStatus.Feasible;
                uncertain |= result.Status == PackingStatus.NotFoundWithinBudget;
                continue;
            }
            if (!verifier.Verify(input, packing, ct).Passed) throw new ContractFailure(ErrorCodes.NeedsManualReview);
            RouteResult route;
            try { route = await RouteAsync(stops, candidate.MoveFinish || basis == extended && extended != remaining); }
            catch (ContractFailure e) when (e.Code == ErrorCodes.NoRoute) { nonPhysical = true; failure = e.Code; continue; }
            var timed = Schedule(stops, route.Legs, trip);
            if (timed.IsEmpty || route.Territory == Territory.ForeignDetected ||
                candidate.MoveFinish && trip.State == TripState.Active && timed[candidate.Pickup].Arrival <= frozenUntil)
            { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }
            var metrics = StopSchedule.Measure(timed, route, trip.StartForCalculation, isRemaining);
            TripTimeComparison comparisonTime = new(baselineMetrics.Time, metrics.Time);
            var change = comparisonTime.Change;
            var distance = metrics.DistanceMeters - baselineMetrics.DistanceMeters;
            var driving = legacyTerms ? route.Total.DrivingSeconds - baseRoute.Total.DrivingSeconds : change.DrivingSeconds;
            var duration = legacyTerms ? (long)(timed[^1].Departure - baseline[^1].Departure).TotalSeconds : change.TotalSeconds;
            if (distance > trip.MaxExtraMeters || duration > trip.MaxExtraSeconds) { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }

            var full = current.Stops.Take(completed).Concat(timed.Skip(active ? 1 : 0)).ToImmutableArray();
            if (!full.Take(frozen).Zip(current.Stops.Take(frozen)).All(pair =>
                    pair.First.Stop == pair.Second.Stop && pair.First.Arrival == pair.Second.Arrival &&
                    pair.First.Departure == pair.Second.Departure) ||
                full.Zip(full.Skip(1)).Any(pair => (pair.First.Stop.ActualAt ?? pair.First.Departure) >
                    (pair.Second.Stop.ActualAt ?? pair.Second.Arrival)))
            { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }
            var plan = new RoutePlanSnapshot(checked(current.Version + 1),
                [.. current.Stops.Take(frozen), .. full.Skip(frozen)],
                active ? JoinHistory(current, completed, route) : route, capacity, metrics);
            if (trip.State == TripState.Active && (finish is not null && requireFinishChange != false ||
                trip.RequiresOriginalFinish(end.Visit.Place.Location)))
            {
                var protectedLegs = Math.Max(0, frozen - 1);
                if (!plan.Route.Legs.Take(protectedLegs).SequenceEqual(current.Route.Legs.Take(protectedLegs)))
                { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }
                plan = plan with
                {
                    Route = plan.Route with { Lines = [.. current.Route.Lines.Take(protectedLegs), .. plan.Route.Lines.Skip(protectedLegs)] }
                };
            }
            if (plan.Route.Territory == Territory.ForeignDetected) { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }
            var inputs = new Inputs(cargo.Version, trip.Version, vehicle.Version, route.ProviderRevision, packing.AlgorithmVersion);
            ImmutableArray<Guid> ids = [pickupId, deliveryId];
            var now = clock.GetUtcNow();
            if (cargo.ExpiresAt <= now) throw new ContractFailure(ErrorCodes.Expired);
            OfferTerms terms = new(cargo.Id, trip.Id, vehicle.Id, trip.DriverId, cargo.ShipperId, cargo.OfferPrice,
                cargo.Pickup.Window, cargo.Delivery.Window, "");
            RecommendationSnapshot recommendation = new(recommendationId, jobId,
                new[] { now.AddSeconds(limits.RecommendationTtlSeconds), cargo.ExpiresAt }.Min(), inputs, terms, plan, packing, distance, driving, duration,
                TripEconomics.Calculate(cargo.OfferPrice, trip.Costs, baseRoute, route, duration, driving),
                fingerprint.Sha256(PlanHashInput.Create(inputs, plan, packing, ids)), MatchingRouteWarnings.From(plan.Route),
                jobId.HasValue ? RecommendationSource.Automatic : RecommendationSource.Manual,
                candidate.MoveFinish ? new(current.Stops[^1].Stop.Visit.Place, stops[^1].Visit.Place) : null,
                Time: legacyTerms ? null : comparisonTime);
            var best = candidate.MoveFinish ? bestMoved : bestKept;
            if (best is null || Rank(recommendation).CompareTo(Rank(best)) < 0)
            {
                best = recommendation with
                {
                    Terms = terms with
                    {
                        TermsHash = fingerprint.Sha256(
                    TermsHashInput.Create(recommendation, cargo, trip, vehicle, ids))
                    }
                };
                if (candidate.MoveFinish) bestMoved = best;
                else bestKept = best;
                if (trip.State == TripState.Active)
                {
                    var comparison = new ActiveRouteComparison(baseRoute.Lines, route.Lines,
                        [.. remaining.Select(s => s.Visit.Place.Location)]);
                    if (candidate.MoveFinish) movedRoutes = comparison;
                    else keptRoutes = comparison;
                }
            }
        }
        string? incompleteReason = candidates.Count > limits.FinalVariants ? VariantBudget : uncertain ? PackingBudget :
            addOriginal && !roomForOriginal ? RouteStopLimit : null;
        bool incomplete = finish is not null && requireFinishChange is null && incompleteReason is not null;
        if (bestMoved is not null && (bestKept is null || Rank(bestMoved).CompareTo(Rank(bestKept)) < 0))
            return (bestMoved with { SearchIncomplete = incomplete }, movedRoutes, incomplete ? incompleteReason : null);
        if (bestKept is not null)
            return (bestKept with { SearchIncomplete = incomplete }, keptRoutes, incomplete ? incompleteReason : null);
        throw new ContractFailure(manual ? ErrorCodes.NeedsManualReview :
            candidates.Count > limits.FinalVariants || uncertain ? ErrorCodes.NotFoundWithinBudget :
            nonPhysical ? ErrorCodes.NoRoute : failure, reason: incompleteReason);

        async Task<RouteResult> RouteAsync(ImmutableArray<Stop> items, bool logicalStops = false)
        {
            RouteRequest request = new([.. items.Select(stop => stop.Visit.Place.Location)], profile);
            bool coincidentFinish = current.Route.Legs[^1] == new Leg(0, 0) &&
                items[^1].Visit.Place.Location == items[^2].Visit.Place.Location;
            var routeStart = Stopwatch.GetTimestamp();
            try { return await (trip.PrimaryOrderId.HasValue || logicalStops || coincidentFinish ||
                trip.RequiresOriginalFinish(end.Visit.Place.Location)
                ? routing.RouteLogicalStopsAsync(request, ct)
                : routing.RouteAsync(request, ct)); }
            finally { MatchingMetrics.RecordStage("routing", routeStart); }
        }

        ImmutableArray<Stop> MoveFinish(ImmutableArray<Stop> items) =>
            items.SetItem(items.Length - 1, finish!.AfterDelivery(items[^1], items[^2],
                original is null ? null : trip.LatestEnd));
    }

    private static (bool Incomplete, decimal NegativeProfit, long Seconds, long Meters) Rank(RecommendationSnapshot r) =>
        (r.Economics.ExtraProfit is null, -(r.Economics.ExtraProfit?.Amount ?? 0), r.AdditionalTotalSeconds, r.AdditionalMeters);

    private static RouteResult JoinHistory(RoutePlanSnapshot old, int completed, RouteResult route)
    {
        var prefix = Math.Max(0, completed - 1);
        var skip = completed == 0 ? 1 : 0;
        var legs = old.Route.Legs.Take(prefix).Concat(route.Legs.Skip(skip)).ToImmutableArray();
        static bool? Combine(bool? a, bool? b) => a == true || b == true ? true : a == false && b == false ? false : null;
        return route with
        {
            Legs = legs,
            Lines = [.. old.Route.Lines.Take(prefix), .. route.Lines.Skip(skip)],
            HasFerry = prefix == 0 ? route.HasFerry : Combine(old.Route.HasFerry, route.HasFerry),
            HasToll = prefix == 0 ? route.HasToll : Combine(old.Route.HasToll, route.HasToll),
            Territory = prefix == 0 || old.Route.Territory == Territory.DomesticConfirmed ? route.Territory :
                old.Route.Territory == Territory.ForeignDetected ? Territory.ForeignDetected : Territory.Unknown,
            Warnings = prefix == 0 ? route.Warnings : [.. old.Route.Warnings.Concat(route.Warnings).Distinct(StringComparer.Ordinal)],
            Total = new(legs.Sum(l => l.DistanceMeters), legs.Sum(l => l.DrivingSeconds)),
            KnownTollCost = null
        };
    }

    private static ImmutableArray<LegCapacity> Capacity(ImmutableArray<Stop> stops,
        Dictionary<Guid, CargoSnapshot> catalog, decimal kg, decimal volume)
    {
        var result = ImmutableArray.CreateBuilder<LegCapacity>(stops.Length - 1);
        for (int i = 0; i < stops.Length - 1; i++)
        {
            var s = stops[i];
            if (s.CargoId is { } id && s.State != StopState.Skipped)
            {
                int sign = s.Kind == StopKind.Pickup ? -1 : 1;
                kg += sign * catalog[id].TotalMassKg;
                volume += sign * catalog[id].TotalVolumeM3;
            }
            if (kg < 0 || volume < 0) return default;
            result.Add(new(s.Id, stops[i + 1].Id, kg, volume));
        }
        return result.MoveToImmutable();
    }

    private static ImmutableArray<TimedStop> Schedule(ImmutableArray<Stop> stops, ImmutableArray<Leg> legs, TripSnapshot trip,
        bool includeTiming = true) => StopSchedule.Build(stops, legs, trip.StartForCalculation,
            trip.LatestEnd, trip.Unavailable, includeTiming);

    private async Task<Dictionary<(Guid, Guid), Leg?>> EstimateArcsAsync(ImmutableArray<Stop> stops,
        Stop pickup, Stop delivery, TruckProfile profile, Stop? original, bool restore, CancellationToken ct)
    {
        Dictionary<(Guid, Guid), Leg?> result = [];
        Stop[] inserted = [pickup, delivery];
        var matrixStops = restore ? stops.Insert(stops.Length - 1, original!) : stops;
        foreach (var group in inserted.Chunk(Math.Min(2, limits.MatrixCells)))
        {
            int width = limits.MatrixCells / group.Length;
            foreach (var chunk in matrixStops.Append(pickup).Chunk(width)) await Read(chunk, group);
            foreach (var chunk in matrixStops.Chunk(width)) await Read(group, chunk);
        }
        if (restore)
        {
            await Read([stops[^2]], [original!]);
            await Read([original!], [stops[^1]]);
        }
        else if (original is not null)
        {
            foreach (var stop in inserted)
            {
                result[(stop.Id, original.Id)] = result[(stop.Id, stops[^1].Id)];
                result[(original.Id, stop.Id)] = result[(stops[^1].Id, stop.Id)];
            }
        }
        return result;

        async Task Read(Stop[] sources, Stop[] targets)
        {
            var cells = await routing.MatrixAsync(new([.. sources.Select(s => s.Visit.Place.Location)],
                [.. targets.Select(s => s.Visit.Place.Location)], profile), ct);
            if (cells.Length != sources.Length * targets.Length) throw new ContractFailure(ErrorCodes.InvalidProviderResponse);
            foreach (var cell in cells)
                result[(sources[cell.SourceIndex].Id, targets[cell.TargetIndex].Id)] = cell.Estimate;
        }
    }
}
