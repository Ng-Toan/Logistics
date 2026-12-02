using Logistics.Contracts.Realtime;
using Microsoft.AspNetCore.SignalR.Client;

namespace Logistics.Admin.Wpf.Services;

public sealed class RealtimeTrackingClient : IAsyncDisposable
{
    private readonly IAuthenticationSession _session;
    private readonly AuthenticationRefreshCoordinator _refresh;
    private readonly HubConnection _connection;
    private readonly CancellationTokenSource _lifetime = new();
    private long? _tripId;
    private bool _disposed;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long,byte> _monitoringTrips=new();

    public event Action<string>? ConnectionChanged;
    public event Action<TripRealtimeSnapshot>? SnapshotReceived;
    public event Action<DriverLocationUpdated>? LocationReceived;
    public event Action<TripStatusUpdated>? StatusReceived;

    public RealtimeTrackingClient(
        IAuthenticationSession session,
        AuthenticationRefreshCoordinator refresh,
        Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        _session = session;
        _refresh = refresh;
        var baseUrl = configuration["Api:BaseUrl"]
            ?? throw new InvalidOperationException("Api:BaseUrl chưa được cấu hình.");
        _connection = new HubConnectionBuilder()
            .WithUrl(new Uri(new Uri(baseUrl), "hubs/logistics"), options => options.AccessTokenProvider = GetAccessTokenAsync)
            .WithAutomaticReconnect(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) })
            .Build();

        _connection.On<DriverLocationUpdated>(nameof(DriverLocationUpdated), update => LocationReceived?.Invoke(update));
        _connection.On<TripStatusUpdated>(nameof(TripStatusUpdated), update => StatusReceived?.Invoke(update));
        _connection.Reconnecting += _ => { ConnectionChanged?.Invoke("Đang kết nối lại..."); return Task.CompletedTask; };
        _connection.Reconnected += async _ =>
        {
            ConnectionChanged?.Invoke("Đã kết nối lại");
            if (_tripId is long tripId) await JoinCoreAsync(tripId);
            foreach(var id in _monitoringTrips.Keys.ToArray()) await _connection.InvokeAsync<TripRealtimeSnapshot>("JoinTrip",id,_lifetime.Token);
        };
        _connection.Closed += async _ =>
        {
            ConnectionChanged?.Invoke("Mất kết nối");
            while (!_disposed && _session.IsAuthenticated && _connection.State == HubConnectionState.Disconnected)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), _lifetime.Token);
                    await _connection.StartAsync(_lifetime.Token);
                    ConnectionChanged?.Invoke("Đã kết nối lại");
                    if (_tripId is long tripId) await JoinCoreAsync(tripId);
                    foreach(var id in _monitoringTrips.Keys.ToArray()) await _connection.InvokeAsync<TripRealtimeSnapshot>("JoinTrip",id,_lifetime.Token);
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { break; }
                catch { /* Keep retrying while the authenticated session is active. */ }
            }
        };
    }

    public async Task JoinTripAsync(long tripId)
    {
        if (_connection.State == HubConnectionState.Disconnected)
        {
            ConnectionChanged?.Invoke("Đang kết nối...");
            await _connection.StartAsync(_lifetime.Token);
            ConnectionChanged?.Invoke("Đã kết nối");
        }
        if (_tripId is long previous && previous != tripId)
            await _connection.InvokeAsync("LeaveTrip", previous, _lifetime.Token);
        try
        {
            await JoinCoreAsync(tripId);
            _tripId = tripId;
        }
        catch
        {
            _tripId = null;
            throw;
        }
    }

    public async Task LeaveTripAsync()
    {
        if (_tripId is long tripId && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("LeaveTrip", tripId, _lifetime.Token);
        _tripId = null;
    }
    public async Task MonitorTripsAsync(IEnumerable<long> ids,CancellationToken ct)
    {
        if(_connection.State==HubConnectionState.Disconnected)await _connection.StartAsync(ct);
        var desired=ids.ToHashSet();
        foreach(var id in _monitoringTrips.Keys.Except(desired).ToArray()) {await _connection.InvokeAsync("LeaveTrip",id,ct);_monitoringTrips.TryRemove(id,out _);}
        foreach(var id in desired.Except(_monitoringTrips.Keys).ToArray()){await _connection.InvokeAsync<TripRealtimeSnapshot>("JoinTrip",id,ct);_monitoringTrips.TryAdd(id,0);}
    }

    private async Task JoinCoreAsync(long tripId)
    {
        var snapshot = await _connection.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", tripId, _lifetime.Token);
        SnapshotReceived?.Invoke(snapshot);
    }

    private Task<string?> GetAccessTokenAsync()
    {
        var attempted = _session.AccessToken;
        var nearExpiry = _session.AccessTokenExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1)
            && !string.IsNullOrWhiteSpace(_session.RefreshToken);
        return _refresh.GetTokenAsync(attempted, nearExpiry, _lifetime.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _tripId = null;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
