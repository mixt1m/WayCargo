using System.Collections.Immutable;
using System.Text.Json.Serialization;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Packing.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Trips.Domain;

public sealed record StopInput(Guid? Id, StopKind Kind, Visit Visit);
public sealed record TripInput(Guid VehicleId, DateTimeOffset Departure, DateTimeOffset LatestEnd,
    ImmutableArray<StopInput> Stops, ImmutableArray<Window> Unavailable,
    long MaxExtraMeters = TripSearchSettings.DefaultExtraMeters,
    long MaxExtraSeconds = TripSearchSettings.DefaultExtraSeconds,
    long FrozenHorizonSeconds = TripSearchSettings.DefaultFrozenSeconds, CostProfile? Costs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TripFinishMode? FinishMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxFinishDistanceKm = null)
{
    private readonly int? searchRadiusKm;

    public int SearchRadiusKm
    {
        get => searchRadiusKm ?? TripSearchRadius.DefaultKm;
        init => searchRadiusKm = value;
    }

    [JsonIgnore]
    public bool HasSearchRadius => searchRadiusKm.HasValue;

    public TripSearchSettings GetSearchSettings() =>
        new(SearchRadiusKm, MaxExtraMeters, MaxExtraSeconds, FrozenHorizonSeconds,
            FinishMode ?? TripFinishMode.Fixed, MaxFinishDistanceKm ?? TripSearchSettings.DefaultFinishDistanceKm);
}
public sealed record OperationalBase(Point Location, DateTimeOffset At);
public sealed record Commitment(Guid OrderId, CargoSnapshot Cargo);

public sealed record Trip(Guid Id, Guid DriverId, long Version, TripState State, TripInput Input,
    long? VehicleVersion, RoutePlanSnapshot? Plan, PackingPlan? Packing,
    ImmutableArray<Commitment> Commitments, ImmutableArray<Placement> Onboard, OperationalBase? Base,
    TruckProfile? AppliedProfile = null, Guid? PrimaryOrderId = null,
    DateTimeOffset? CompletedAt = null, bool FinishedEarly = false)
{
    public Guid VehicleId => Input.VehicleId;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TripCosts? PlannedCosts
    {
        get
        {
            if (Plan?.Metrics is not { } metrics) return null;
            try
            {
                return TripCosts.Calculate(Input.Costs ?? new(null, null, null, null, null), metrics.DistanceMeters,
                    metrics.Time.DrivingSeconds, metrics.Time.TotalSeconds, metrics.Toll?.Amount);
            }
            catch (OverflowException)
            {
                return null;
            }
        }
    }

    public static Trip Create(Guid driverId, TripInput input) =>
        new(Guid.CreateVersion7(), driverId, 1, TripState.Draft, Normalize(input, null), null, null, null, [], [], null);

    public static Trip CreateInitial(InitialTripAssignment initial, CargoSnapshot cargo, TruckProfile profile)
    {
        var plan = initial.Route;
        if (initial.TripId == Guid.Empty || initial.OrderId == Guid.Empty || initial.DriverId == Guid.Empty ||
            initial.VehicleVersion <= 0 || cargo.State != CargoState.Published || plan.Version != 1 ||
            plan.Stops.Length != 4 || plan.Route.Territory == Territory.ForeignDetected ||
            plan.Route.Legs.Length != 3 || plan.Route.Lines.Length != 3 ||
            !plan.Stops.Select(item => item.Stop.Kind).SequenceEqual(
                [StopKind.Start, StopKind.Pickup, StopKind.Delivery, StopKind.End]) ||
            plan.Stops.Select(item => item.Stop.Id).Distinct().Count() != 4 ||
            plan.Stops.Any(item => item.Stop.Id == Guid.Empty || item.Stop.OrderId is not null ||
                item.Stop.State != StopState.Pending || item.Stop.ActualAt is not null) ||
            plan.Stops.Zip(plan.Stops.Skip(1)).Any(pair => pair.First.Departure > pair.Second.Arrival))
            throw new ContractFailure(ErrorCodes.StateConflict, initial.TripId);

        var start = plan.Stops[0].Stop;
        var pickup = plan.Stops[1].Stop;
        var delivery = plan.Stops[2].Stop;
        var end = plan.Stops[3].Stop;
        var interval = new Window(initial.Departure, initial.LatestEnd);
        if (pickup.CargoId != cargo.Id || delivery.CargoId != cargo.Id || pickup.Visit != cargo.Pickup ||
            delivery.Visit != cargo.Delivery || start.CargoId is not null || end.CargoId is not null ||
            start.Visit != new Visit(initial.Origin, interval, 0) || end.Visit != new Visit(cargo.Delivery.Place, interval, 0) ||
            plan.Route.Legs[^1] != new Leg(0, 0) || plan.Stops[^1].Departure != plan.Stops[2].Departure)
            throw new ContractFailure(ErrorCodes.StateConflict, initial.TripId);

        var settings = initial.SearchSettings ?? new();
        var input = new TripInput(initial.VehicleId, initial.Departure, initial.LatestEnd,
            [new(start.Id, StopKind.Start, start.Visit), new(end.Id, StopKind.End, end.Visit)], initial.Unavailable,
            settings.MaxExtraMeters, settings.MaxExtraSeconds, settings.FrozenHorizonSeconds, initial.Costs,
            settings.FinishMode, settings.MaxFinishDistanceKm)
        { SearchRadiusKm = settings.SearchRadiusKm };
        var anchored = plan with
        {
            Stops = [.. plan.Stops.Select(item => item.Stop.CargoId is null
                ? item : item with { Stop = item.Stop with { OrderId = initial.OrderId } })]
        };
        return new(initial.TripId, initial.DriverId, 1, TripState.Planned, Normalize(input, input), initial.VehicleVersion,
            anchored, initial.Packing, [new(initial.OrderId, cargo)], [], null, profile, initial.OrderId);
    }

    public Trip CancelInitial(Guid orderId)
    {
        Require(PrimaryOrderId == orderId && State is TripState.Planned or TripState.Active &&
            Commitments.Length == 1 && Commitments[0].OrderId == orderId && Onboard.IsEmpty &&
            Plan!.Stops.Count(item => item.Stop.OrderId == orderId && item.Stop.State == StopState.Pending) == 2);
        return Next() with { State = TripState.Cancelled, Commitments = [] };
    }

    public Trip Edit(TripInput input)
    {
        Require(State is TripState.Draft or TripState.Planned or TripState.Active);
        var next = Normalize(input, Input);
        if (State == TripState.Active || !Commitments.IsEmpty)
        {
            Require(next.VehicleId == VehicleId && next.Stops[0].Id == Input.Stops[0].Id &&
                next.Stops[^1].Id == Input.Stops[^1].Id);
        }
        if (State == TripState.Active)
        {
            Require(next.Departure == Input.Departure && next.Stops[0] == Input.Stops[0]);
        }
        if (OriginalFinishStop is not null && (HasMovedFinish || HasOriginalFinishStop))
        {
            Require(next.Stops[^1] == Input.Stops[^1]);
        }
        else if (PrimaryOrderId.HasValue)
        {
            Require(next.Stops[^1].Visit.Place == Input.Stops[^1].Visit.Place &&
                next.Stops[^1].Visit.ServiceSeconds == Input.Stops[^1].Visit.ServiceSeconds);
        }
        return HasSameItinerary(next) && next.GetSearchSettings() == Input.GetSearchSettings() &&
            next.Costs == (Input.Costs ?? new(null, null, null, null, null))
            ? this : Next() with { Input = next };
    }

    public bool HasSameItinerary(TripInput input) =>
        Input.VehicleId == input.VehicleId && Input.Departure == input.Departure && Input.LatestEnd == input.LatestEnd &&
        Input.Stops.SequenceEqual(input.Stops) && Input.Unavailable.SequenceEqual(input.Unavailable);

    public Trip ChangeSearchRadius(int radiusKm)
    {
        Require(State is TripState.Draft or TripState.Planned or TripState.Active);
        (Input.GetSearchSettings() with { SearchRadiusKm = radiusKm }).Validate();
        return radiusKm == Input.SearchRadiusKm
            ? this
            : Next() with { Input = Input with { SearchRadiusKm = radiusKm } };
    }

    public Trip WithPlan(RoutePlanSnapshot plan, long vehicleVersion)
    {
        Require(State is TripState.Draft or TripState.Planned && Commitments.IsEmpty);
        return Next() with { Plan = plan, State = TripState.Planned, VehicleVersion = vehicleVersion };
    }

    public Trip Activate(DateTimeOffset now, long vehicleVersion)
    {
        Require(State == TripState.Planned && VehicleVersion == vehicleVersion && now < Input.LatestEnd);
        if (now < Input.Departure)
            throw new ContractFailure(ErrorCodes.TripDepartureNotReached, Id);
        return Next() with { State = TripState.Active };
    }

    public Trip UpdateBase(OperationalBase operationalBase, DateTimeOffset now)
    {
        Require(State == TripState.Active);
        if (operationalBase.Location is null || operationalBase.At.Offset != TimeSpan.Zero ||
            operationalBase.At < (Base?.At ?? Input.Departure) || operationalBase.At > now ||
            operationalBase.At >= Input.LatestEnd)
        {
            throw new ContractFailure(ErrorCodes.InvalidInput, Id);
        }

        return Next() with { Base = operationalBase };
    }

    public Trip Finish(DateTimeOffset now)
    {
        Require(State == TripState.Active && Plan!.Stops.All(stop => stop.Stop.State == StopState.Completed)
            && Onboard.IsEmpty);
        return CompleteTrip(now, early: false);
    }

    public Trip FinishEarly(DateTimeOffset now)
    {
        Require(State == TripState.Active && Plan is not null);
        if (!Onboard.IsEmpty)
            throw new ContractFailure(ErrorCodes.TripCargoOnboard, Id);

        var stops = Plan!.Stops.Select(item => item.Stop).ToArray();
        if (stops.Any(stop => stop.OrderId.HasValue &&
                stop.Kind is StopKind.Pickup or StopKind.Delivery && stop.State != StopState.Completed) ||
            Commitments.Any(commitment => !stops.Any(stop => stop.OrderId == commitment.OrderId &&
                stop.Kind == StopKind.Delivery && stop.State == StopState.Completed)))
            throw new ContractFailure(ErrorCodes.TripOrdersOutstanding, Id);

        return CompleteTrip(now, early: true);
    }

    private Trip CompleteTrip(DateTimeOffset now, bool early) =>
        Next() with { State = TripState.Completed, CompletedAt = now, FinishedEarly = early };

    public Trip Cancel()
    {
        Require(State is TripState.Draft or TripState.Planned && Commitments.IsEmpty);
        return Next() with { State = TripState.Cancelled };
    }

    public Trip Complete(Guid stopId, Guid? orderId, StopKind? kind, DateTimeOffset at)
    {
        Require(State == TripState.Active && at.Offset == TimeSpan.Zero && (Base is null || at >= Base.At));
        var pending = Plan!.Stops.FirstOrDefault(item => item.Stop.State != StopState.Completed);
        Require(pending is not null && pending.Stop.Id == stopId && pending.Stop.OrderId == orderId
            && (kind is null || pending.Stop.Kind == kind));
        var index = Plan.Stops.IndexOf(pending!);
        Require(index == 0 ? at >= Input.Departure : at >= Plan.Stops[index - 1].Stop.ActualAt);
        var onboard = Onboard;
        if (orderId is { } order)
        {
            var commitment = Commitments.SingleOrDefault(item => item.OrderId == order);
            Require(commitment is not null && Packing is not null && kind is StopKind.Pickup or StopKind.Delivery);
            var operation = kind == StopKind.Pickup ? LoadOperation.Pickup : LoadOperation.Delivery;
            var steps = Packing!.Steps.Where(step => step.Move.StopId == stopId &&
                step.Move.CargoId == commitment!.Cargo.Id && step.Move.Kind == operation).ToArray();
            Require(steps.Select(step => step.Placement.PieceId).ToHashSet()
                .SetEquals(commitment!.Cargo.Pieces.Select(piece => piece.Id)));
            foreach (var step in steps)
            {
                var placement = step.Placement;
                var loaded = onboard.FirstOrDefault(item => item.PieceId == placement.PieceId);
                Require(operation == LoadOperation.Pickup ? loaded is null : loaded == placement);
                onboard = operation == LoadOperation.Pickup ? onboard.Add(placement) : onboard.Remove(placement);
            }
        }

        Require(Plan.Version < long.MaxValue);
        var completed = pending! with { Stop = pending!.Stop with { State = StopState.Completed, ActualAt = at } };
        return Next() with
        {
            Plan = Plan with { Version = checked(Plan.Version + 1), Stops = Plan.Stops.SetItem(index, completed) },
            Onboard = onboard,
            Base = new(completed.Stop.Visit.Place.Location, at)
        };
    }

    public Trip Next() => Version == long.MaxValue
        ? throw new ContractFailure(ErrorCodes.StateConflict, Id)
        : this with { Version = Version + 1 };

    public TripSnapshot Snapshot()
    {
        Require(State is TripState.Planned or TripState.Active && Plan is not null);
        var origin = Base?.Location ?? Input.Stops[0].Visit.Place.Location;
        return new(Id, Version, DriverId, VehicleId, State, origin, Base?.At ?? Input.Departure,
            Input.LatestEnd, Input.Unavailable, Input.MaxExtraMeters, Input.MaxExtraSeconds,
            Input.FrozenHorizonSeconds, Input.Costs!, Plan!, Packing,
            [.. Commitments.Select(item => item.Cargo)], Onboard,
            Input.SearchRadiusKm * TripSearchRadius.MetersPerKm, PrimaryOrderId, GetFlexibleFinish(), OriginalFinishStop);
    }

    public FlexibleFinish? GetFlexibleFinish() => Input.FinishMode == TripFinishMode.Flexible
        ? new(Input.Stops[^1].Visit.Place, Input.MaxFinishDistanceKm ?? TripSearchSettings.DefaultFinishDistanceKm)
        : null;

    [JsonIgnore]
    public bool HasMovedFinish => Plan is { } plan &&
        plan.Stops[^1].Stop.Visit.Place.Location != Input.Stops[^1].Visit.Place.Location;

    // The trip ID is reserved for its original finish waypoint in every plan version.
    [JsonIgnore]
    public Stop? OriginalFinishStop => PrimaryOrderId.HasValue ? null :
        new(Id, StopKind.Waypoint, StopState.Pending, null, null, Input.Stops[^1].Visit, null);

    [JsonIgnore]
    public bool HasOriginalFinishStop => Plan?.Stops.Any(item => item.Stop.Id == Id) == true;

    public ImmutableArray<Stop> RestoreOriginalFinish(ImmutableArray<Stop> stops)
    {
        if (!HasMovedFinish || HasOriginalFinishStop || OriginalFinishStop is not { } original) return stops;
        Require(stops.Length < 50 && stops[^1].State == StopState.Pending);
        return stops.Insert(stops.Length - 1, original);
    }

    public void Require(bool condition)
    {
        if (!condition)
        {
            throw new ContractFailure(ErrorCodes.StateConflict, Id);
        }
    }

    private static TripInput Normalize(TripInput input, TripInput? previous)
    {
        var radiusKm = input.HasSearchRadius ? input.SearchRadiusKm : previous?.SearchRadiusKm ?? TripSearchRadius.DefaultKm;
        input = input with
        {
            FinishMode = input.FinishMode ?? previous?.FinishMode,
            MaxFinishDistanceKm = input.MaxFinishDistanceKm ?? previous?.MaxFinishDistanceKm
        };
        (input.GetSearchSettings() with { SearchRadiusKm = radiusKm }).Validate();
        if (input.VehicleId == Guid.Empty || !ValidWindow(new(input.Departure, input.LatestEnd)) ||
            input.LatestEnd - input.Departure > TimeSpan.FromDays(365) ||
            input.Stops.IsDefault || input.Stops.Length is < 2 or > 50 ||
            input.Unavailable.IsDefault || input.Unavailable.Length > 100 ||
            input.Stops.Any(stop => stop is null || !ValidVisit(stop.Visit)) ||
            input.Stops[0].Kind != StopKind.Start || input.Stops[^1].Kind != StopKind.End ||
            input.Stops.Skip(1).SkipLast(1).Any(stop => stop.Kind is not (StopKind.Waypoint or StopKind.Break)) ||
            input.Stops.Any(stop => stop.Kind == StopKind.Break && stop.Visit.ServiceSeconds == 0) ||
            input.Stops.Any(stop => stop.Id is { } id && !(previous?.Stops.Any(old => old.Id == id) ?? false)) ||
            input.Stops.Where(stop => stop.Id.HasValue).Select(stop => stop.Id).Distinct().Count() !=
                input.Stops.Count(stop => stop.Id.HasValue) ||
            input.Unavailable.Any(window => window is null || !ValidWindow(window)))
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        var unavailable = input.Unavailable.OrderBy(window => window.Start).ToImmutableArray();
        if (unavailable.Zip(unavailable.Skip(1)).Any(pair => pair.First.End > pair.Second.Start))
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        var costs = input.Costs ?? new(null, null, null, null, null);
        if (new[] { costs.LitersPer100Km, costs.RubPerLiter, costs.OperatingRubPerKm, costs.DrivingRubPerHour,
                costs.ServiceWaitRubPerHour }.Any(value => value is < 0 or > 999_999_999_999_999.99m ||
                    value.HasValue && decimal.Round(value.Value, 2) != value))
        {
            throw new ContractFailure(ErrorCodes.InvalidInput);
        }

        return input with
        {
            Stops = [.. input.Stops.Select(stop => stop with { Id = stop.Id ?? Guid.CreateVersion7() })],
            Unavailable = unavailable,
            Costs = costs,
            SearchRadiusKm = radiusKm
        };
    }

    private static bool ValidWindow(Window window) => window.Start.Offset == TimeSpan.Zero &&
        window.End.Offset == TimeSpan.Zero && window.Start < window.End;

    private static bool ValidVisit(Visit? visit) =>
        visit is { Place: { Location: not null, DisplayAddress.Length: > 0 and <= 500, TimeZoneId.Length: > 0 and <= 100 },
            Window: not null, ServiceSeconds: >= 0 and <= 604_800 } &&
        !string.IsNullOrWhiteSpace(visit.Place.DisplayAddress) && ValidWindow(visit.Window) &&
        (visit.Place.TimeZoneId == "UTC" || TimeZoneInfo.TryConvertIanaIdToWindowsId(visit.Place.TimeZoneId, out _));
}
