using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Cargo.Application;

public sealed record CargoRequest(string Key, string Hash);

public sealed record CreateCargo(CargoTerms Terms, CargoRequest Request) : ICommand<Result<CargoDetails>>;

public sealed record ReviseCargo(Guid Id, Func<long, Error?> CheckVersion,
    Func<CargoTerms, Result<CargoTerms>> ApplyPatch) : ICommand<Result<CargoDetails>>;

public sealed record PublishCargo(Guid Id, Func<long, Error?> CheckVersion, DateTimeOffset? ExpiresAt,
    CargoRequest Request) : ICommand<Result<CargoDetails>>;

public sealed record CancelCargo(Guid Id, Func<long, Error?> CheckVersion, CargoRequest Request)
    : ICommand<Result<CargoDetails>>;

// Lock order of every cargo command: idempotency key → Identity user → Cargo → Orders applications.
public sealed class CargoCommands(ICurrentActor currentActor, IActorReader actors, ICargoStore store,
    ICargoTransaction transaction, IApplicationInvalidationPort applications)
    : ICommandHandler<CreateCargo, Result<CargoDetails>>,
      ICommandHandler<ReviseCargo, Result<CargoDetails>>,
      ICommandHandler<PublishCargo, Result<CargoDetails>>,
      ICommandHandler<CancelCargo, Result<CargoDetails>>
{
    public Task<Result<CargoDetails>> HandleAsync(CreateCargo command, CancellationToken ct) =>
        ExecuteAsync(CargoOperations.Create, command.Request, async (ownerId, correlation, token) =>
        {
            var groups = Prepare(command.Terms.Groups, []);
            var terms = command.Terms with { Groups = groups ?? command.Terms.Groups };
            if (Validate(terms) is { } invalid)
            {
                return Failure(invalid);
            }

            if (groups is null)
            {
                return Failure(new(ErrorCodes.InvalidInput, Errors: Field("groups", "Unknown group ID.")));
            }

            var listing = CargoListing.Create(ownerId, terms, await transaction.UtcNowAsync(token));
            await store.InsertAsync(listing.Current, token);
            return Success(listing.Current);
        }, ct);

    public Task<Result<CargoDetails>> HandleAsync(ReviseCargo command, CancellationToken ct) =>
        ExecuteAsync(null, null, (ownerId, correlation, token) => ChangeAsync(command.Id, ownerId, command.CheckVersion,
            async (listing, now, innerToken) =>
            {
                var patched = command.ApplyPatch(listing.Current.Terms);
                if (!patched.IsSuccess)
                {
                    return patched.Error;
                }

                if (Prepare(patched.Value.Groups, listing.Current.Terms.Groups) is not { } groups)
                {
                    return new(ErrorCodes.InvalidInput, command.Id, Field("groups", "Unknown group ID."));
                }

                var terms = patched.Value with { Groups = groups };
                if (Validate(terms) is { } invalid)
                {
                    return invalid;
                }

                if (listing.State == CargoState.Published && terms.Pickup.Window.End <= now)
                {
                    return new(ErrorCodes.InvalidInput, command.Id,
                        Field("pickup.window", "A published cargo needs a pickup window that has not ended."));
                }

                bool wasPublished = listing.State == CargoState.Published;
                if (Refuse(listing.Revise(terms, out bool changed), command.Id) is { } refused)
                {
                    return refused;
                }

                if (changed)
                {
                    long expected = listing.Version - 1;
                    await store.UpdateAsync(listing.Current, expected, termsChanged: true, innerToken);
                    if (wasPublished)
                    {
                        await applications.InvalidateForCargoAsync(listing.Id, listing.Version, CargoReasons.Revised,
                            innerToken);
                        await AppendAsync(listing, CargoEventTypes.Revised, now, correlation, innerToken);
                    }
                }

                return null;
            }, correlation, token), ct);

    public Task<Result<CargoDetails>> HandleAsync(PublishCargo command, CancellationToken ct) =>
        ExecuteAsync(CargoOperations.Publish, command.Request, (ownerId, correlation, token) => ChangeAsync(command.Id,
            ownerId, command.CheckVersion, async (listing, now, innerToken) =>
            {
                if (Validate(listing.Current.Terms) is { } invalid)
                {
                    return invalid;
                }

                var pickupEnd = listing.Current.Terms.Pickup.Window.End;
                if (pickupEnd <= now)
                {
                    return new(ErrorCodes.InvalidInput, command.Id,
                        Field("pickup.window", "The pickup window has already ended."));
                }

                var expiresAt = command.ExpiresAt ?? Min(pickupEnd, now + CargoLimits.MaxPublication);
                bool republished = listing.State == CargoState.Expired;
                string? refusal = listing.Publish(expiresAt, now);
                if (refusal == CargoRefusals.InvalidInput)
                {
                    return new(ErrorCodes.InvalidInput, command.Id, Field("expiresAt",
                        "The publication must end in the future, within 30 days and before the pickup window ends."));
                }

                if (Refuse(refusal, command.Id) is { } refused)
                {
                    return refused;
                }

                await store.UpdateAsync(listing.Current, listing.Version - 1, termsChanged: false, innerToken);
                await AppendAsync(listing, republished ? CargoEventTypes.Republished : CargoEventTypes.Published, now,
                    correlation, innerToken);
                return null;
            }, correlation, token), ct);

    public Task<Result<CargoDetails>> HandleAsync(CancelCargo command, CancellationToken ct) =>
        ExecuteAsync(CargoOperations.Cancel, command.Request, (ownerId, correlation, token) => ChangeAsync(command.Id,
            ownerId, command.CheckVersion, async (listing, now, innerToken) =>
            {
                bool wasPublished = listing.State == CargoState.Published;
                if (Refuse(listing.Cancel(), command.Id) is { } refused)
                {
                    return refused;
                }

                await store.UpdateAsync(listing.Current, listing.Version - 1, termsChanged: false, innerToken);
                if (wasPublished)
                {
                    await applications.InvalidateForCargoAsync(listing.Id, listing.Version, CargoReasons.Cancelled,
                        innerToken);
                    await AppendAsync(listing, CargoEventTypes.Cancelled, now, correlation, innerToken);
                }

                return null;
            }, correlation, token), ct);

    private async Task<Result<CargoDetails>> ChangeAsync(Guid id, Guid ownerId, Func<long, Error?> checkVersion,
        Func<CargoListing, DateTimeOffset, CancellationToken, Task<Error?>> change, Guid correlation, CancellationToken ct)
    {
        var state = await store.GetAsync(id, ReadMode.ForUpdate, ct);
        if (state is null || state.OwnerId != ownerId)
        {
            return Failure(new(ErrorCodes.NotFound, id));
        }

        if (checkVersion(state.Version) is { } precondition)
        {
            return Failure(precondition);
        }

        var listing = CargoListing.Restore(state);
        var now = await transaction.UtcNowAsync(ct);
        return await change(listing, now, ct) is { } error ? Failure(error) : Success(listing.Current);
    }

    private Task<Result<CargoDetails>> ExecuteAsync(string? operation, CargoRequest? request,
        Func<Guid, Guid, CancellationToken, Task<Result<CargoDetails>>> work, CancellationToken ct)
    {
        if (currentActor.UserId is not { } ownerId)
        {
            return Task.FromResult(Failure(new(ErrorCodes.Unauthorized)));
        }

        return transaction.ExecuteAsync(async token =>
        {
            CargoRequestKey? key = operation is null || request is null
                ? null
                : new(ownerId, operation, request.Key, request.Hash);
            var replay = key is null ? null : await transaction.ReserveAsync(key, token);
            if (CargoAccess.Check(await actors.GetAsync(ownerId, ReadMode.ForUpdate, token), BusinessRole.Shipper) is
                { } denied)
            {
                return Failure(denied);
            }

            if (replay is not null)
            {
                return replay.RequestHash == key!.RequestHash && replay.Response is { } response
                    ? Result<CargoDetails>.Success(response)
                    : Failure(new(ErrorCodes.StateConflict));
            }

            var result = await work(ownerId, Guid.CreateVersion7(), token);
            if (key is not null && result.IsSuccess)
            {
                await transaction.CompleteAsync(key, result.Value, token);
            }

            return result;
        }, result => result.IsSuccess, ct);
    }

    private Task AppendAsync(CargoListing listing, string type, DateTimeOffset now, Guid correlation,
        CancellationToken ct) => transaction.AppendAsync(CargoEvents.Create(listing.Current, type, now, correlation), ct);

    private static ImmutableArray<CargoGroup>? Prepare(ImmutableArray<CargoGroup> groups,
        ImmutableArray<CargoGroup> previous)
    {
        // Expansion into place IDs happens only after the declared counts are within limits.
        if (groups.IsDefaultOrEmpty || groups.Length > CargoLimits.MaxGroups ||
            groups.Any(group => group.Quantity is < 1 or > CargoLimits.MaxQuantity) ||
            groups.Sum(group => (long)group.Quantity) > CargoLimits.MaxPieces)
        {
            return groups.IsDefault ? [] : groups.Select(group => group with { PieceIds = [] }).ToImmutableArray();
        }

        return CargoListing.AssignIds(groups, previous);
    }

    private static Error? Validate(CargoTerms terms)
    {
        var errors = CargoValidation.Validate(terms);
        return errors.IsEmpty ? null : new(ErrorCodes.InvalidInput, Errors: errors);
    }

    private static Error? Refuse(string? refusal, Guid id) => refusal is null ? null : new(refusal, id);

    private static ImmutableDictionary<string, ImmutableArray<string>> Field(string path, string message) =>
        ImmutableDictionary<string, ImmutableArray<string>>.Empty.Add(path, [message]);

    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;

    private static Result<CargoDetails> Success(CargoListingState state) =>
        Result<CargoDetails>.Success(CargoViews.Details(state));

    private static Result<CargoDetails> Failure(Error error) => Result<CargoDetails>.Failure(error);
}

public static class CargoAccess
{
    public static Error? Check(ActorSnapshot? actor, BusinessRole role) =>
        actor is null || !actor.Enabled ? new(ErrorCodes.AccountSuspended)
        : !actor.Roles.Contains(role) ? new(ErrorCodes.Forbidden)
        : null;
}

public static class CargoEvents
{
    public static IntegrationEvent<CargoChanged> Create(CargoListingState state, string type, DateTimeOffset now,
        Guid correlation) => new(Guid.CreateVersion7(), type, IntegrationEvent<CargoChanged>.CurrentSchemaVersion,
        state.Id, state.Version, now, correlation, correlation,
        new(state.Id, state.OwnerId, state.State, state.AssignedOrderId));
}
