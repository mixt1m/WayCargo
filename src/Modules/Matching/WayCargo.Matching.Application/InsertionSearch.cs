using System.Collections.Immutable;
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
    public SearchLimits Limits => limits;
    private sealed record Baseline(Guid TripId, long TripVersion, long VehicleVersion, RouteResult Route);
    private Baseline? activeBaseline;

    public Task<RecommendationSnapshot> RecalculateAsync(RecommendationSnapshot submitted, CargoSnapshot cargo,
        TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct)
    {
        if (submitted.Terms.TripId != trip.Id || submitted.Terms.CargoId != cargo.Id ||
            submitted.Terms.VehicleId != vehicle.Id || submitted.Terms.DriverId != trip.DriverId ||
            submitted.Terms.ShipperId != cargo.ShipperId)
            throw new ContractFailure(ErrorCodes.StateConflict);

        var inserted = submitted.ProposedRoute.Stops.Where(s => s.Stop.CargoId == cargo.Id).ToArray();
        if (inserted.Length != 2 || inserted[0].Stop.Kind != StopKind.Pickup || inserted[1].Stop.Kind != StopKind.Delivery)
            throw new ContractFailure(ErrorCodes.StateConflict);
        return ComputeAsync(submitted.JobId, submitted.Id, inserted[0].Stop.Id, inserted[1].Stop.Id,
            cargo, trip, vehicle, ct);
    }

    public async Task<RecommendationSnapshot> ComputeAsync(Guid? jobId, Guid recommendationId, Guid pickupId,
        Guid deliveryId, CargoSnapshot cargo, TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct) =>
        (await ComputeWithComparisonAsync(jobId, recommendationId, pickupId, deliveryId, cargo, trip, vehicle, ct)).Snapshot;

    public async Task<(RecommendationSnapshot Snapshot, ActiveRouteComparison? ActiveRoutes)> ComputeWithComparisonAsync(
        Guid? jobId, Guid recommendationId, Guid pickupId,
        Guid deliveryId, CargoSnapshot cargo, TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!vehicle.Active || vehicle.Id != trip.VehicleId || vehicle.DriverId != trip.DriverId ||
            trip.State is not (TripState.Active or TripState.Planned) || cargo.State != CargoState.Published ||
            trip.Commitments.Any(c => c.Id == cargo.Id) || cargo.OfferPrice.Currency != "RUB")
            throw new ContractFailure(ErrorCodes.StateConflict);
        if (cargo.ExpiresAt <= clock.GetUtcNow()) throw new ContractFailure(ErrorCodes.Expired);
        if (vehicle.Interior is not { } body) throw new ContractFailure(ErrorCodes.NeedsManualReview);
        decimal volume = (decimal)body.LengthMm * body.WidthMm * body.HeightMm / 1_000_000_000;
        if (cargo.TotalMassKg > vehicle.MaxPayloadKg || cargo.TotalVolumeM3 > volume)
            throw new ContractFailure(ErrorCodes.ProvenInfeasible);
        if (cargo.Pieces.Length > 128) throw new ContractFailure(ErrorCodes.NotFoundWithinBudget);
        foreach (var piece in cargo.Pieces)
        {
            if (!piece.ConstraintsKnown || piece.Shape != "Cuboid" || piece.Size is not { } size)
                throw new ContractFailure(ErrorCodes.NeedsManualReview);
            // Sorting the three sides gives a necessary fit condition over all orthogonal rotations.
            if (new[] { size.LengthMm, size.WidthMm, size.HeightMm }.Order()
                .Zip(new[] { body.LengthMm, body.WidthMm, body.HeightMm }.Order()).Any(p => p.First > p.Second))
                throw new ContractFailure(ErrorCodes.ProvenInfeasible);
            if (piece.IncompatibleTags.Intersect(vehicle.Tags, StringComparer.Ordinal).Any() ||
                piece.RequiredTemperature is { } required && vehicle.OperatingRange is { } range &&
                (required.MinCelsius > range.MaxCelsius || required.MaxCelsius < range.MinCelsius))
                throw new ContractFailure(ErrorCodes.ProvenInfeasible);
        }
        if (cargo.Pickup.Window.End < trip.StartForCalculation || cargo.Delivery.Window.Start > trip.LatestEnd)
            throw new ContractFailure(ErrorCodes.NoRoute);

        var current = trip.CurrentRoute;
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
            throw new ContractFailure(ErrorCodes.NotFoundWithinBudget);
        int frozen = current.Stops.TakeWhile(s => s.Stop.State != StopState.Pending ||
            s.Arrival <= trip.StartForCalculation.AddSeconds(trip.FrozenHorizonSeconds)).Count();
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
                baseRoute = await routing.RouteAsync(Request(remaining), ct);
                activeBaseline = new(trip.Id, trip.Version, vehicle.Version, baseRoute);
            }
        }
        var baseline = Schedule(remaining, baseRoute.Legs, trip);
        if (baseline.IsEmpty) throw new ContractFailure(ErrorCodes.NoRoute);
        Stop pickup = new(pickupId, StopKind.Pickup, StopState.Pending, cargo.Id, null, cargo.Pickup, null);
        Stop delivery = new(deliveryId, StopKind.Delivery, StopState.Pending, cargo.Id, null, cargo.Delivery, null);
        var estimates = await EstimateArcsAsync(remaining, pickup, delivery, profile, ct);
        for (int i = 1; i < remaining.Length; i++)
            estimates[(remaining[i - 1].Id, remaining[i].Id)] = baseRoute.Legs[i - 1];

        var candidates = new List<(long Duration, long Meters, int Pickup, int Delivery)>();
        bool physicalOnly = true;
        bool estimatedNoRoute = false;
        for (int i = first; i < remaining.Length; i++)
        {
            for (int j = i + 1; j <= remaining.Length; j++)
            {
                ct.ThrowIfCancellationRequested();
                // Extending delivery one stop further adds exactly one occupied baseline leg.
                var existing = current.Capacity[completed + j - 2 - (active ? 1 : 0)];
                if (cargo.TotalMassKg > existing.RemainingKg || cargo.TotalVolumeM3 > existing.RemainingM3)
                {
                    break;
                }
                physicalOnly = false;
                var stops = remaining.Insert(i, pickup).Insert(j, delivery);
                var arcs = stops.Zip(stops.Skip(1), (a, b) => estimates[(a.Id, b.Id)]).ToArray();
                if (arcs.Any(leg => leg is null)) { estimatedNoRoute = true; continue; }
                var legs = arcs.Select(leg => leg!).ToImmutableArray();
                var timed = Schedule(stops, legs, trip);
                if (!timed.IsEmpty)
                    candidates.Add(((long)(timed[^1].Departure - baseline[^1].Departure).TotalSeconds,
                        legs.Sum(l => l.DistanceMeters), i, j));
                else estimatedNoRoute = true;
            }
        }

        candidates.Sort();
        var catalog = trip.Commitments.Add(cargo).ToDictionary(c => c.Id);
        string failure = physicalOnly ? ErrorCodes.ProvenInfeasible : ErrorCodes.NoRoute;
        bool uncertain = false;
        bool manual = false;
        bool nonPhysical = estimatedNoRoute;
        RecommendationSnapshot? best = null;
        ActiveRouteComparison? activeRoutes = null;
        foreach (var candidate in candidates.Take(limits.FinalVariants))
        {
            ct.ThrowIfCancellationRequested();
            var stops = remaining.Insert(candidate.Pickup, pickup).Insert(candidate.Delivery, delivery);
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
            var result = solver.Solve(input, limits.PackingExpansions, ct);
            if (result.Status != PackingStatus.Feasible || result.Plan is not { } packing)
            {
                failure = result.Status == PackingStatus.Feasible ? ErrorCodes.NeedsManualReview : result.Status.ToString();
                manual |= result.Status is PackingStatus.NeedsManualReview or PackingStatus.Feasible;
                uncertain |= result.Status == PackingStatus.NotFoundWithinBudget;
                continue;
            }
            if (!verifier.Verify(input, packing, ct).Passed) throw new ContractFailure(ErrorCodes.NeedsManualReview);
            RouteResult route;
            try { route = await routing.RouteAsync(Request(stops), ct); }
            catch (ContractFailure e) when (e.Code == ErrorCodes.NoRoute) { nonPhysical = true; failure = e.Code; continue; }
            var timed = Schedule(stops, route.Legs, trip);
            if (timed.IsEmpty || route.Territory == Territory.ForeignDetected) { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }
            var distance = route.Total.DistanceMeters - baseRoute.Total.DistanceMeters;
            var driving = route.Total.DrivingSeconds - baseRoute.Total.DrivingSeconds;
            var duration = (long)(timed[^1].Departure - baseline[^1].Departure).TotalSeconds;
            if (distance > trip.MaxExtraMeters || duration > trip.MaxExtraSeconds) { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }

            var full = current.Stops.Take(completed).Concat(timed.Skip(active ? 1 : 0)).ToImmutableArray();
            if (!full.Take(frozen).SequenceEqual(current.Stops.Take(frozen)) ||
                full.Zip(full.Skip(1)).Any(pair => (pair.First.Stop.ActualAt ?? pair.First.Departure) >
                    (pair.Second.Stop.ActualAt ?? pair.Second.Arrival)))
            { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }
            var plan = new RoutePlanSnapshot(checked(current.Version + 1), full,
                active ? JoinHistory(current, completed, route) : route, capacity);
            if (plan.Route.Territory == Territory.ForeignDetected) { nonPhysical = true; failure = ErrorCodes.NoRoute; continue; }
            var inputs = new Inputs(cargo.Version, trip.Version, vehicle.Version, route.ProviderRevision, packing.AlgorithmVersion);
            ImmutableArray<Guid> ids = [pickupId, deliveryId];
            var warnings = plan.Route.Warnings.AsEnumerable();
            if (plan.Route.Territory == Territory.Unknown) warnings = warnings.Append("TerritoryUnknown");
            if (plan.Route.HasFerry != false) warnings = warnings.Append(plan.Route.HasFerry == true ? "Ferry" : "FerryUnknown");
            var now = clock.GetUtcNow();
            if (cargo.ExpiresAt <= now) throw new ContractFailure(ErrorCodes.Expired);
            OfferTerms terms = new(cargo.Id, trip.Id, vehicle.Id, trip.DriverId, cargo.ShipperId, cargo.OfferPrice,
                cargo.Pickup.Window, cargo.Delivery.Window, "");
            RecommendationSnapshot recommendation = new(recommendationId, jobId,
                new[] { now.AddSeconds(limits.RecommendationTtlSeconds), cargo.ExpiresAt }.Min(), inputs, terms, plan, packing, distance, driving, duration,
                TripEconomics.Calculate(cargo.OfferPrice, trip.Costs, baseRoute, route, duration),
                fingerprint.Sha256(PlanHashInput.Create(inputs, plan, packing, ids)), [.. warnings.Distinct().Order(StringComparer.Ordinal)],
                jobId.HasValue ? RecommendationSource.Automatic : RecommendationSource.Manual);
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
                if (trip.State == TripState.Active)
                    activeRoutes = new(baseRoute.Lines, route.Lines, [.. remaining.Select(s => s.Visit.Place.Location)]);
            }
        }
        if (best is not null) return (best, activeRoutes);
        throw new ContractFailure(manual ? ErrorCodes.NeedsManualReview :
            candidates.Count > limits.FinalVariants || uncertain ? ErrorCodes.NotFoundWithinBudget :
            nonPhysical ? ErrorCodes.NoRoute : failure);

        RouteRequest Request(ImmutableArray<Stop> items) => new([.. items.Select(s => s.Visit.Place.Location)], profile);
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

    private static ImmutableArray<TimedStop> Schedule(ImmutableArray<Stop> stops, ImmutableArray<Leg> legs, TripSnapshot trip)
    {
        if (legs.Length != stops.Length - 1) throw new ContractFailure(ErrorCodes.InvalidProviderResponse);
        var timed = ImmutableArray.CreateBuilder<TimedStop>(stops.Length);
        var time = trip.StartForCalculation;
        for (int i = 0; i < stops.Length; i++)
        {
            var s = stops[i];
            var arrival = i == 0 ? time : TravelTime.SlotEnd(time, legs[i - 1].DrivingSeconds, trip.Unavailable);
            time = TravelTime.SlotEnd(arrival > s.Visit.Window.Start ? arrival : s.Visit.Window.Start,
                s.Visit.ServiceSeconds, s.Kind == StopKind.Break ? [] : trip.Unavailable);
            if (time > s.Visit.Window.End || time > trip.LatestEnd) return [];
            timed.Add(new(s, arrival, time));
        }
        return timed.MoveToImmutable();
    }

    private async Task<Dictionary<(Guid, Guid), Leg?>> EstimateArcsAsync(ImmutableArray<Stop> stops,
        Stop pickup, Stop delivery, TruckProfile profile, CancellationToken ct)
    {
        Dictionary<(Guid, Guid), Leg?> result = [];
        Stop[] inserted = [pickup, delivery];
        foreach (var group in inserted.Chunk(Math.Min(2, limits.MatrixCells)))
        {
            int width = limits.MatrixCells / group.Length;
            foreach (var chunk in stops.Append(pickup).Chunk(width)) await Read(chunk, group);
            foreach (var chunk in stops.Chunk(width)) await Read(group, chunk);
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
