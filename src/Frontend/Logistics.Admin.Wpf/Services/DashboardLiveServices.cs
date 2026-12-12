using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.Realtime;

namespace Logistics.Admin.Wpf.Services;

public sealed record DashboardLiveServices(Func<MapTileOptions> MapOptions, Func<IDashboardRealtimeClient> Realtime);

public interface IDashboardRealtimeClient : IAsyncDisposable
{
    event Action<DriverLocationUpdated>? LocationReceived;
    event Action<TripStatusUpdated>? StatusReceived;
    event Action<string>? ConnectionChanged;
    Task MonitorAsync(IEnumerable<long> tripIds, CancellationToken ct);
}

// Each Dashboard owns its connection; monitoring here must not alter the separate Tracking screen's groups.
public sealed class DashboardRealtimeClient(RealtimeTrackingClient client) : IDashboardRealtimeClient
{
    public event Action<DriverLocationUpdated>? LocationReceived { add => client.LocationReceived += value; remove => client.LocationReceived -= value; }
    public event Action<TripStatusUpdated>? StatusReceived { add => client.StatusReceived += value; remove => client.StatusReceived -= value; }
    public event Action<string>? ConnectionChanged { add => client.ConnectionChanged += value; remove => client.ConnectionChanged -= value; }
    public Task MonitorAsync(IEnumerable<long> tripIds, CancellationToken ct) => client.MonitorTripsAsync(tripIds, ct);
    public ValueTask DisposeAsync() => client.DisposeAsync();
}
