using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Cargo.Application;

// Exactly one of the two views: the owner's full listing or a carrier's card.
public sealed record CargoView(CargoDetails? Owner, CargoCard? Card)
{
    public long Version => Owner?.Version ?? Card!.Version;
}

public sealed record GetCargo(Guid Id) : IQuery<Result<CargoView>>;

public sealed record GetPublishedCargoDetails(Guid Id) : IQuery<Result<PublishedCargoPublication>>;

public sealed record ListMyCargo(CargoState? State, Guid? After, int Limit) : IQuery<Result<CargoPage<CargoDetails>>>;

public sealed record ListPublishedCargo(Guid? After, int Limit) : IQuery<Result<CargoPage<CargoCard>>>;

public sealed class CargoQueries(ICurrentActor currentActor, IActorReader actors, ICargoStore store,
    ICargoTransaction transaction, CargoSettings settings, IPublicProfileReader profiles)
    : IQueryHandler<GetCargo, Result<CargoView>>,
      IQueryHandler<GetPublishedCargoDetails, Result<PublishedCargoPublication>>,
      IQueryHandler<ListMyCargo, Result<CargoPage<CargoDetails>>>,
      IQueryHandler<ListPublishedCargo, Result<CargoPage<CargoCard>>>
{
    public async Task<Result<CargoView>> HandleAsync(GetCargo query, CancellationToken ct)
    {
        if (await ActorAsync(ct) is not { } actor)
        {
            return Result<CargoView>.Failure(new(currentActor.UserId is null
                ? ErrorCodes.Unauthorized : ErrorCodes.AccountSuspended));
        }

        var state = await store.GetAsync(query.Id, ReadMode.Snapshot, ct);
        if (state is not null && state.OwnerId == actor.Id)
        {
            return Result<CargoView>.Success(new(CargoViews.Details(state), null));
        }

        // A carrier sees a card only while the cargo is in search; anything else is hidden as missing.
        return await IsPublishedForCarrierAsync(state, actor, ct)
            ? Result<CargoView>.Success(new(null, CargoViews.Card(state!)))
            : Result<CargoView>.Failure(new(ErrorCodes.NotFound, query.Id));
    }

    public async Task<Result<PublishedCargoPublication>> HandleAsync(GetPublishedCargoDetails query, CancellationToken ct)
    {
        var publication = await GetCarrierPublicationAsync(query.Id, ct);
        if (!publication.IsSuccess)
            return Result<PublishedCargoPublication>.Failure(publication.Error);

        var state = publication.Value;
        var profile = await profiles.GetAsync(state.OwnerId, ct);
        return Result<PublishedCargoPublication>.Success(new(CargoViews.Card(state), state.Terms.Pickup.Place,
            state.Terms.Delivery.Place, state.OwnerId, profile?.DisplayName));
    }

    public async Task<Result<Guid>> GetPublishedShipperAsync(Guid id, CancellationToken ct)
    {
        var publication = await GetCarrierPublicationAsync(id, ct);
        return publication.IsSuccess
            ? Result<Guid>.Success(publication.Value.OwnerId)
            : Result<Guid>.Failure(publication.Error);
    }

    private async Task<Result<CargoListingState>> GetCarrierPublicationAsync(Guid id, CancellationToken ct)
    {
        if (await ActorAsync(ct) is not { } actor)
        {
            return Result<CargoListingState>.Failure(new(currentActor.UserId is null
                ? ErrorCodes.Unauthorized : ErrorCodes.AccountSuspended));
        }

        var state = await store.GetAsync(id, ReadMode.Snapshot, ct);
        if (state is null || !await IsPublishedForCarrierAsync(state, actor, ct))
        {
            return Result<CargoListingState>.Failure(new(ErrorCodes.NotFound, id));
        }

        return Result<CargoListingState>.Success(state);
    }

    private async Task<bool> IsPublishedForCarrierAsync(CargoListingState? state, ActorSnapshot actor, CancellationToken ct) =>
        state is { State: CargoState.Published, ExpiresAt: { } expiresAt } &&
        actor.Roles.Contains(BusinessRole.Driver) && expiresAt > await transaction.UtcNowAsync(ct);

    public async Task<Result<CargoPage<CargoDetails>>> HandleAsync(ListMyCargo query, CancellationToken ct)
    {
        if (await AuthorizeAsync(BusinessRole.Shipper, ct) is { } denied)
        {
            return Result<CargoPage<CargoDetails>>.Failure(denied);
        }

        if (!IsLimit(query.Limit) || query.State is { } state && !Enum.IsDefined(state))
        {
            return Result<CargoPage<CargoDetails>>.Failure(new(ErrorCodes.BadRequest));
        }

        var rows = await store.ListByOwnerAsync(currentActor.UserId!.Value, query.State,
            new(query.After, query.Limit + 1), ct);
        return Result<CargoPage<CargoDetails>>.Success(Page(rows, query.Limit, CargoViews.Details));
    }

    public async Task<Result<CargoPage<CargoCard>>> HandleAsync(ListPublishedCargo query, CancellationToken ct)
    {
        if (await CheckCatalogAccessAsync(query.Limit, ct) is { } denied)
        {
            return Result<CargoPage<CargoCard>>.Failure(denied);
        }

        var rows = await store.ListPublishedAsync(new(query.After, query.Limit + 1), ct);
        return Result<CargoPage<CargoCard>>.Success(Page(rows, query.Limit, CargoViews.Card));
    }

    public async Task<Error?> CheckCatalogAccessAsync(int limit, CancellationToken ct) =>
        await AuthorizeAsync(BusinessRole.Driver, ct) ?? (IsLimit(limit) ? null : new Error(ErrorCodes.BadRequest));

    private bool IsLimit(int limit) => limit >= 1 && limit <= settings.MaxPageSize;

    private static CargoPage<T> Page<T>(ImmutableArray<CargoListingState> rows, int limit,
        Func<CargoListingState, T> view)
    {
        var items = rows.Take(limit).ToImmutableArray();
        return new([.. items.Select(view)], rows.Length > limit ? items[^1].Id : null);
    }

    private async Task<Error?> AuthorizeAsync(BusinessRole role, CancellationToken ct) =>
        currentActor.UserId is null ? new(ErrorCodes.Unauthorized) : CargoAccess.Check(await ActorAsync(ct), role);

    private async Task<ActorSnapshot?> ActorAsync(CancellationToken ct)
    {
        if (currentActor.UserId is not { } userId)
        {
            return null;
        }

        var actor = await actors.GetAsync(userId, ReadMode.Snapshot, ct);
        return actor is { Enabled: true } ? actor : null;
    }
}

// Trusted internal reads for Matching and Orders.
public sealed class CargoReadService(ICargoStore store, ICargoTransaction transaction) : ICargoReadService
{
    public const int MaxBatch = 200;

    public async Task<CargoSnapshot?> GetAsync(Guid cargoId, ReadMode mode, CancellationToken ct)
    {
        if (mode == ReadMode.ForUpdate && !transaction.InTransaction)
        {
            throw new InvalidOperationException("ForUpdate requires the shared command transaction.");
        }

        var state = await store.GetAsync(cargoId, mode, ct);
        return state is null ? null : CargoListing.Restore(state).ToSnapshot();
    }

    public async Task<ImmutableArray<CargoSnapshot>> GetPublishedAsync(ImmutableArray<Guid> cargoIds,
        CancellationToken ct)
    {
        ValidateBatch(cargoIds);

        if (cargoIds.IsEmpty)
        {
            return [];
        }

        var now = await transaction.UtcNowAsync(ct);
        var found = (await store.GetManyAsync(cargoIds, ct)).ToDictionary(state => state.Id);
        return [.. cargoIds
            .Select(id => found.GetValueOrDefault(id))
            .Where(state => state is { State: CargoState.Published, ExpiresAt: { } expiresAt } && expiresAt > now)
            .Select(state => CargoListing.Restore(state!).ToSnapshot()!)];
    }

    public Task<ImmutableDictionary<Guid, long>> GetPublishedVersionsAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct)
    {
        ValidateBatch(cargoIds);
        return cargoIds.IsEmpty ? Task.FromResult(ImmutableDictionary<Guid, long>.Empty)
            : store.GetPublishedVersionsAsync(cargoIds, ct);
    }

    private static void ValidateBatch(ImmutableArray<Guid> cargoIds)
    {
        if (cargoIds.IsDefault || cargoIds.Length > MaxBatch || cargoIds.Distinct().Count() != cargoIds.Length)
            throw new ContractFailure(ErrorCodes.InvalidInput);
    }
}

// Only the Orders coordinator calls this, inside its transaction and after checking participants.
public sealed class CargoAssignment(ICargoStore store, ICargoTransaction transaction) : ICargoAssignmentPort
{
    public Task AssignAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct) =>
        ChangeAsync(cargoId, CargoEventTypes.Assigned, (listing, now) => listing.Assign(expectedVersion, orderId, now),
            ct);

    public Task CancelAssignmentAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct) =>
        ChangeAsync(cargoId, null, (listing, now) => listing.CancelAssignment(expectedVersion, orderId, now), ct);

    public Task CompleteAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct) =>
        ChangeAsync(cargoId, CargoEventTypes.Completed, (listing, _) => listing.Complete(expectedVersion, orderId), ct);

    private async Task ChangeAsync(Guid cargoId, string? type, Func<CargoListing, DateTimeOffset, string?> change,
        CancellationToken ct)
    {
        if (!transaction.InTransaction)
        {
            throw new InvalidOperationException("Cargo assignment requires the shared command transaction.");
        }

        var state = await store.GetAsync(cargoId, ReadMode.ForUpdate, ct) ??
            throw new ContractFailure(ErrorCodes.NotFound, cargoId);
        var listing = CargoListing.Restore(state);
        var now = await transaction.UtcNowAsync(ct);
        if (change(listing, now) is { } refusal)
        {
            throw new ContractFailure(refusal, cargoId);
        }

        await store.UpdateAsync(listing.Current, state.Version, termsChanged: false, ct);
        type ??= listing.State == CargoState.Published ? CargoEventTypes.Republished : CargoEventTypes.Expired;
        var correlation = Guid.CreateVersion7();
        await transaction.AppendAsync(CargoEvents.Create(listing.Current, type, now, correlation), ct);
    }
}

// Worker: reads a bounded batch of due IDs, then expires each one under its own lock and transaction.
public sealed class CargoExpiry(ICargoStore store, ICargoTransaction transaction,
    IApplicationInvalidationPort applications, CargoSettings settings)
{
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        int expired = 0;
        foreach (var id in await store.DueForExpiryAsync(settings.ExpiryBatchSize, ct))
        {
            if (await transaction.ExecuteAsync(token => ExpireAsync(id, token), done => done, ct))
            {
                expired++;
            }
        }

        return expired;
    }

    private async Task<bool> ExpireAsync(Guid id, CancellationToken ct)
    {
        var state = await store.GetAsync(id, ReadMode.ForUpdate, ct);
        if (state is null)
        {
            return false;
        }

        var listing = CargoListing.Restore(state);
        var now = await transaction.UtcNowAsync(ct);
        // Re-checked under the lock: an edit, assignment or cancellation may have won the race.
        if (listing.Expire(now) is not null)
        {
            return false;
        }

        await store.UpdateAsync(listing.Current, state.Version, termsChanged: false, ct);
        await applications.InvalidateForCargoAsync(id, listing.Version, CargoReasons.Expired, ct);
        await transaction.AppendAsync(CargoEvents.Create(listing.Current, CargoEventTypes.Expired, now,
            Guid.CreateVersion7()), ct);
        return true;
    }
}
