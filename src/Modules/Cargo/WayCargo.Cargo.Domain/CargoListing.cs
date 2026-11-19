using System.Collections.Immutable;
using System.Numerics;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;

namespace WayCargo.Cargo.Domain;

// A transition is accepted (null) or refused with a shared error code.
public static class CargoRefusals
{
    public const string StateConflict = "StateConflict";
    public const string StaleVersion = "StaleVersion";
    public const string Expired = "Expired";
    public const string InvalidInput = "InvalidInput";
}

public sealed record CargoListingState(Guid Id, Guid OwnerId, long Version, CargoState State, CargoTerms Terms,
    DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt, DateTimeOffset? ExpiresAt, Guid? AssignedOrderId);

// Draft → Published → Assigned → Completed; Draft/Published → Cancelled; Published → Expired → Published.
// Terms of Draft, Published and Expired cargo can be edited; only Published edits reach other modules.
// Terms are editable only before assignment. The planning snapshot exists after the first publication,
// and published terms stay as they were for Assigned, Completed, Cancelled and Expired cargo.
public sealed class CargoListing
{
    private CargoListing(CargoListingState state) => Current = state;

    public CargoListingState Current { get; private set; }

    public Guid Id => Current.Id;
    public long Version => Current.Version;
    public CargoState State => Current.State;

    public static CargoListing Create(Guid ownerId, CargoTerms terms, DateTimeOffset now) =>
        new(new(Guid.CreateVersion7(), ownerId, 1, CargoState.Draft, terms, now, null, null, null));

    public static CargoListing Restore(CargoListingState state) => new(state);

    public bool IsEditable => State is CargoState.Draft or CargoState.Published or CargoState.Expired;

    // Returns whether anything changed. A changed published cargo needs a new version for every reader.
    public string? Revise(CargoTerms terms, out bool changed)
    {
        changed = false;
        if (!IsEditable)
        {
            return CargoRefusals.StateConflict;
        }

        if (Same(Current.Terms, terms))
        {
            return null;
        }

        changed = true;
        // A publication never outlives the pickup window it advertises.
        var expiresAt = Current.ExpiresAt is { } end && end > terms.Pickup.Window.End ? terms.Pickup.Window.End
            : Current.ExpiresAt;
        Current = Current with { Terms = terms, Version = Next(), ExpiresAt = expiresAt };
        return null;
    }

    public string? Publish(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (State is not (CargoState.Draft or CargoState.Expired))
        {
            return CargoRefusals.StateConflict;
        }

        if (expiresAt <= now || expiresAt > now + CargoLimits.MaxPublication ||
            expiresAt > Current.Terms.Pickup.Window.End)
        {
            return CargoRefusals.InvalidInput;
        }

        Current = Current with
        {
            State = CargoState.Published,
            Version = Next(),
            ExpiresAt = expiresAt,
            PublishedAt = Current.PublishedAt ?? now
        };
        return null;
    }

    public string? Cancel()
    {
        if (State is not (CargoState.Draft or CargoState.Published))
        {
            return CargoRefusals.StateConflict;
        }

        Current = Current with { State = CargoState.Cancelled, Version = Next() };
        return null;
    }

    public string? Expire(DateTimeOffset now)
    {
        if (State != CargoState.Published || Current.ExpiresAt > now)
        {
            return CargoRefusals.StateConflict;
        }

        Current = Current with { State = CargoState.Expired, Version = Next() };
        return null;
    }

    public string? Assign(long expectedVersion, Guid orderId, DateTimeOffset now)
    {
        if (Version != expectedVersion)
        {
            return CargoRefusals.StaleVersion;
        }

        if (State != CargoState.Published || orderId == Guid.Empty)
        {
            return CargoRefusals.StateConflict;
        }

        if (Current.ExpiresAt <= now)
        {
            return CargoRefusals.Expired;
        }

        Current = Current with { State = CargoState.Assigned, Version = Next(), AssignedOrderId = orderId };
        return null;
    }

    // A cancelled order before loading returns the cargo to search, or Expired once its publication has ended.
    public string? CancelAssignment(long expectedVersion, Guid orderId, DateTimeOffset now)
    {
        if (State != CargoState.Assigned || Current.AssignedOrderId != orderId)
        {
            return CargoRefusals.StateConflict;
        }

        if (Version != expectedVersion)
        {
            return CargoRefusals.StaleVersion;
        }

        Current = Current with
        {
            State = Current.ExpiresAt > now ? CargoState.Published : CargoState.Expired,
            Version = Next(),
            AssignedOrderId = null
        };
        return null;
    }

    public string? Complete(long expectedVersion, Guid orderId)
    {
        if (State != CargoState.Assigned || Current.AssignedOrderId != orderId)
        {
            return CargoRefusals.StateConflict;
        }

        if (Version != expectedVersion)
        {
            return CargoRefusals.StaleVersion;
        }

        Current = Current with { State = CargoState.Completed, Version = Next() };
        return null;
    }

    // Null before the first publication: there is nothing for planning yet.
    public CargoSnapshot? ToSnapshot() => Current.PublishedAt is null || Current.ExpiresAt is not { } expiresAt
        ? null
        : new(Id, Version, Current.OwnerId, State, Current.Terms.Pickup.ToContract(), Current.Terms.Delivery.ToContract(),
            Pieces(Current.Terms.Groups), TotalMassKg(Current.Terms.Groups), TotalVolumeM3(Current.Terms.Groups),
            Current.Terms.Price, expiresAt);

    public static ImmutableArray<Piece> Pieces(ImmutableArray<CargoGroup> groups)
    {
        var pieces = ImmutableArray.CreateBuilder<Piece>(groups.Sum(group => group.Quantity));
        foreach (var group in groups)
        {
            decimal volume = CargoMath.PieceVolume(group);
            foreach (var pieceId in group.PieceIds)
            {
                pieces.Add(new(pieceId, group.Shape, group.Size, group.MassKg, volume, group.AllowedOrientations,
                    group.Stackable, group.MaxTopMassKg, group.UniformMass, group.RequiredTemperature, group.Tags,
                    group.IncompatibleTags, group.ConstraintsKnown));
            }
        }

        return pieces.ToImmutable();
    }

    public static decimal TotalMassKg(ImmutableArray<CargoGroup> groups) =>
        groups.Sum(group => group.MassKg * group.Quantity);

    // Boxes are summed in whole mm³ and divided once; other shapes add their declared volume.
    public static decimal TotalVolumeM3(ImmutableArray<CargoGroup> groups)
    {
        BigInteger cubicMillimetres = BigInteger.Zero;
        decimal declared = 0m;
        foreach (var group in groups)
        {
            if (group.Shape == CargoGroup.Cuboid && group.Size is { } size)
            {
                cubicMillimetres += new BigInteger(size.LengthMm) * size.WidthMm * size.HeightMm * group.Quantity;
            }
            else
            {
                declared += (group.DeclaredVolumeM3 ?? 0m) * group.Quantity;
            }
        }

        return CargoMath.Volume(cubicMillimetres) + declared;
    }

    // Keeps group and piece IDs of an edited form stable. A group without an ID is new; an ID the cargo does
    // not have is refused. Quantity changes keep the first IDs and add or drop places at the end.
    public static ImmutableArray<CargoGroup>? AssignIds(ImmutableArray<CargoGroup> incoming,
        ImmutableArray<CargoGroup> previous)
    {
        var known = previous.IsDefault ? [] : previous.ToDictionary(group => group.Id);
        var result = ImmutableArray.CreateBuilder<CargoGroup>(incoming.Length);
        foreach (var group in incoming)
        {
            if (group.Id == Guid.Empty)
            {
                result.Add(group with { Id = Guid.CreateVersion7(), PieceIds = NewIds(group.Quantity) });
                continue;
            }

            if (!known.TryGetValue(group.Id, out var before))
            {
                return null;
            }

            var ids = before.PieceIds.Take(group.Quantity).Concat(NewIds(group.Quantity - before.PieceIds.Length));
            result.Add(group with { PieceIds = [.. ids] });
        }

        return result.MoveToImmutable();
    }

    private static ImmutableArray<Guid> NewIds(int count) =>
        count <= 0 ? [] : [.. Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7())];

    private long Next() => checked(Version + 1);

    private static bool Same(CargoTerms left, CargoTerms right) =>
        left.Title == right.Title && left.Description == right.Description && left.Pickup == right.Pickup &&
        left.Delivery == right.Delivery && left.Price == right.Price && left.Groups.Length == right.Groups.Length &&
        left.Groups.Zip(right.Groups).All(pair => SameGroup(pair.First, pair.Second));

    private static bool SameGroup(CargoGroup left, CargoGroup right) =>
        left with
        {
            AllowedOrientations = [],
            Tags = [],
            IncompatibleTags = [],
            PieceIds = []
        } == right with
        {
            AllowedOrientations = [],
            Tags = [],
            IncompatibleTags = [],
            PieceIds = []
        } &&
        left.AllowedOrientations.SequenceEqual(right.AllowedOrientations) && left.Tags.SequenceEqual(right.Tags) &&
        left.IncompatibleTags.SequenceEqual(right.IncompatibleTags) && left.PieceIds.SequenceEqual(right.PieceIds);
}
