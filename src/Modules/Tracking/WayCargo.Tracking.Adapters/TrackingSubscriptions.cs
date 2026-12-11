using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Tracking.Application;
using WayCargo.Trips.Contracts.V1;

namespace WayCargo.Tracking.Presentation;

// Local to the API process. The closed demo runs one API instance per broker namespace.
public sealed class TrackingSubscriptions
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Subscription> _active = [];

    internal Subscription? Open(string connectionId, Guid orderId, Guid viewerId)
    {
        lock (_gate)
        {
            if (_active.Count >= 1000 || _active.ContainsKey(connectionId))
            {
                return null;
            }
            var subscription = new Subscription(orderId, viewerId);
            _active.Add(connectionId, subscription);
            return subscription;
        }
    }

    internal Task Close(string connectionId)
    {
        lock (_gate)
        {
            return _active.Remove(connectionId, out var subscription)
                ? subscription.CancellationCompleted : Task.CompletedTask;
        }
    }

    internal void Bind(Subscription subscription, TrackingGrant grant)
    {
        lock (_gate)
        {
            subscription.Grant = grant;
        }
    }

    public void Observe(OrderChanged change)
    {
        if (change.State is OrderState.Closed or OrderState.Cancelled)
        {
            Revoke(subscription => subscription.OrderId == change.OrderId);
        }
    }

    public void Observe(TripChanged change)
    {
        if (change.State is TripState.Completed or TripState.Cancelled)
        {
            Revoke(subscription => subscription.Grant?.TripId == change.TripId);
        }
    }

    public void Observe(UserSuspended change) => Revoke(subscription => subscription.ViewerId == change.UserId ||
        subscription.Grant?.DriverId == change.UserId || subscription.Grant?.ShipperId == change.UserId);

    private void Revoke(Func<Subscription, bool> matches)
    {
        lock (_gate)
        {
            foreach (var subscription in _active.Values.Where(matches))
            {
                if (!subscription.Revocation.IsCancellationRequested)
                {
                    subscription.CancellationCompleted = subscription.Revocation.CancelAsync();
                }
            }
        }
    }

    internal sealed class Subscription(Guid orderId, Guid viewerId)
    {
        public Guid OrderId { get; } = orderId;
        public Guid ViewerId { get; } = viewerId;
        public TrackingGrant? Grant { get; set; }
        public CancellationTokenSource Revocation { get; } = new();
        public Task CancellationCompleted { get; set; } = Task.CompletedTask;
    }
}
