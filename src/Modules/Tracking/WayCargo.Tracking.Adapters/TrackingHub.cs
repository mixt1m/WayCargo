using System.Runtime.CompilerServices;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

using WayCargo.Identity.Contracts.V1;
using WayCargo.Tracking.Application;

namespace WayCargo.Tracking.Presentation;

[Authorize]
public sealed class TrackingHub(ICurrentActor actor, IServiceScopeFactory scopes, TrackingSubscriptions subscriptions,
    TrackingOptions options, TimeProvider clock) : Hub
{
    public async IAsyncEnumerable<LatestPosition> WatchOrder(Guid orderId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (actor.UserId is not { } viewerId || viewerId == Guid.Empty || orderId == Guid.Empty)
        {
            throw new HubException("NotFound");
        }
        var connectionId = Context.ConnectionId;
        var subscription = subscriptions.Open(connectionId, orderId, viewerId) ?? throw new HubException("Busy");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, subscription.Revocation.Token);
        try
        {
            LatestPosition? previous = null;
            while (!lifetime.IsCancellationRequested && !subscription.Revocation.IsCancellationRequested)
            {
                var current = await ReadAsync(subscription, lifetime.Token);
                if (lifetime.IsCancellationRequested || subscription.Revocation.IsCancellationRequested)
                {
                    yield break;
                }
                if (current is null)
                {
                    throw new HubException("NotFound");
                }
                if (current != previous)
                {
                    yield return current;
                    previous = current;
                }

                if (!await WaitForNextReadAsync(lifetime.Token))
                {
                    yield break;
                }
            }
        }
        finally
        {
            try
            {
                await subscriptions.Close(connectionId);
            }
            finally
            {
                subscription.Revocation.Dispose();
            }
        }
    }

    private async Task<LatestPosition?> ReadAsync(TrackingSubscriptions.Subscription subscription, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var access = scope.ServiceProvider.GetRequiredService<TrackingAccess>();
            var grant = await access.GetGrantAsync(subscription.OrderId, subscription.ViewerId, ct);
            if (grant is null)
            {
                return null;
            }
            subscriptions.Bind(subscription, grant);
            var service = scope.ServiceProvider.GetRequiredService<TrackingService>();
            var snapshot = await service.LatestAsync(grant, ct);
            if (snapshot.Position is null)
            {
                return snapshot;
            }
            var confirmed = await access.GetGrantAsync(subscription.OrderId, subscription.ViewerId, ct);
            return confirmed is not null && confirmed.Allows(grant.TripId, snapshot.Position)
                ? snapshot : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Access or storage could not be verified. No cached position is sent.
            throw new HubException("Unavailable");
        }
    }

    private async Task<bool> WaitForNextReadAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(options.SubscriptionPollSeconds), clock, ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
