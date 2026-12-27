using Logistics.Contracts.Realtime;
using Microsoft.AspNetCore.SignalR.Client;

namespace Logistics.Admin.Wpf.Services;

internal interface IRealtimeHubConnection : IAsyncDisposable
{
    HubConnectionState State { get; }
    event Func<Exception?, Task>? Reconnecting;
    event Func<string?, Task>? Reconnected;
    event Func<Exception?, Task>? Closed;
    void OnLocationUpdated(Action<DriverLocationUpdated> handler);
    void OnStatusUpdated(Action<TripStatusUpdated> handler);
    Task StartAsync(CancellationToken cancellationToken);
    Task<TripRealtimeSnapshot> JoinTripAsync(long tripId, CancellationToken cancellationToken);
    Task LeaveTripAsync(long tripId, CancellationToken cancellationToken);
}

internal sealed class SignalRRealtimeHubConnection(HubConnection connection) : IRealtimeHubConnection
{
    public HubConnectionState State => connection.State;

    public event Func<Exception?, Task>? Reconnecting
    {
        add => connection.Reconnecting += value;
        remove => connection.Reconnecting -= value;
    }

    public event Func<string?, Task>? Reconnected
    {
        add => connection.Reconnected += value;
        remove => connection.Reconnected -= value;
    }

    public event Func<Exception?, Task>? Closed
    {
        add => connection.Closed += value;
        remove => connection.Closed -= value;
    }

    public void OnLocationUpdated(Action<DriverLocationUpdated> handler) =>
        connection.On(nameof(DriverLocationUpdated), handler);

    public void OnStatusUpdated(Action<TripStatusUpdated> handler) =>
        connection.On(nameof(TripStatusUpdated), handler);

    public Task StartAsync(CancellationToken cancellationToken) =>
        connection.StartAsync(cancellationToken);

    public Task<TripRealtimeSnapshot> JoinTripAsync(long tripId, CancellationToken cancellationToken) =>
        connection.InvokeAsync<TripRealtimeSnapshot>("JoinTrip", tripId, cancellationToken);

    public Task LeaveTripAsync(long tripId, CancellationToken cancellationToken) =>
        connection.InvokeAsync("LeaveTrip", tripId, cancellationToken);

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

public sealed class RealtimeTrackingClient : IAsyncDisposable
{
    private readonly IAuthenticationSession _session;
    private readonly AuthenticationRefreshCoordinator? _refresh;
    private readonly IRealtimeHubConnection _connection;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _intentLock = new();
    private readonly HashSet<long> _monitoredTrips = [];
    private readonly HashSet<long> _confirmedGroups = [];
    private readonly TimeSpan _reconnectDelay;
    private long? _selectedTripId;
    private volatile bool _disposed;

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
        _reconnectDelay = TimeSpan.FromSeconds(5);
        var baseUrl = configuration["Api:BaseUrl"]
            ?? throw new InvalidOperationException("Api:BaseUrl chưa được cấu hình.");
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(new Uri(baseUrl), "hubs/logistics"), options => options.AccessTokenProvider = GetAccessTokenAsync)
            .WithAutomaticReconnect(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) })
            .Build();
        _connection = new SignalRRealtimeHubConnection(hub);
        WireConnectionEvents();
    }

    internal RealtimeTrackingClient(
        IAuthenticationSession session,
        IRealtimeHubConnection connection,
        TimeSpan? reconnectDelay = null)
    {
        _session = session;
        _connection = connection;
        _reconnectDelay = reconnectDelay ?? TimeSpan.FromSeconds(5);
        WireConnectionEvents();
    }

    private void WireConnectionEvents()
    {
        _connection.OnLocationUpdated(update =>
        {
            if (!_disposed)
            {
                LocationReceived?.Invoke(update);
            }
        });
        _connection.OnStatusUpdated(update =>
        {
            if (!_disposed)
            {
                StatusReceived?.Invoke(update);
            }
        });
        _connection.Reconnecting += _ =>
        {
            lock (_intentLock)
            {
                _confirmedGroups.Clear();
            }

            RaiseConnectionChanged("Đang kết nối lại...");
            return Task.CompletedTask;
        };
        _connection.Reconnected += async _ =>
        {
            lock (_intentLock)
            {
                _confirmedGroups.Clear();
            }

            RaiseConnectionChanged("Đã kết nối lại");
            try
            {
                await _gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (_disposed || _connection.State != HubConnectionState.Connected)
                    {
                        return;
                    }

                    await ReconcileLockedAsync(_lifetime.Token, emitSnapshotFor: null, throwOnSelectedFailure: false)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch
            {
                // Keep retrying on subsequent reconnects or explicit calls.
            }
        };
        _connection.Closed += async _ =>
        {
            lock (_intentLock)
            {
                _confirmedGroups.Clear();
            }

            RaiseConnectionChanged("Mất kết nối");
            while (!_disposed && _session.IsAuthenticated && _connection.State == HubConnectionState.Disconnected)
            {
                try
                {
                    await Task.Delay(_reconnectDelay, _lifetime.Token).ConfigureAwait(false);
                    if (_disposed || !_session.IsAuthenticated || _connection.State != HubConnectionState.Disconnected)
                    {
                        break;
                    }

                    await _gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                    try
                    {
                        if (_disposed || !_session.IsAuthenticated || _connection.State != HubConnectionState.Disconnected)
                        {
                            continue;
                        }

                        await _connection.StartAsync(_lifetime.Token).ConfigureAwait(false);
                        lock (_intentLock)
                        {
                            _confirmedGroups.Clear();
                        }

                        RaiseConnectionChanged("Đã kết nối lại");
                        await ReconcileLockedAsync(_lifetime.Token, emitSnapshotFor: null, throwOnSelectedFailure: false)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    // Keep retrying while the authenticated session is active.
                }
            }
        };
    }

    public async Task JoinTripAsync(long tripId)
    {
        lock (_intentLock)
        {
            if (_disposed)
            {
                return;
            }

            _selectedTripId = tripId;
        }

        await _gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            if (_disposed || _connection.State == HubConnectionState.Reconnecting)
            {
                return;
            }

            if (_connection.State == HubConnectionState.Disconnected)
            {
                RaiseConnectionChanged("Đang kết nối...");
                await _connection.StartAsync(_lifetime.Token).ConfigureAwait(false);
                RaiseConnectionChanged("Đã kết nối");
            }

            await ReconcileLockedAsync(_lifetime.Token, emitSnapshotFor: tripId, throwOnSelectedFailure: true)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task LeaveTripAsync()
    {
        lock (_intentLock)
        {
            if (_disposed)
            {
                return;
            }

            _selectedTripId = null;
        }

        try
        {
            await _gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed || _connection.State != HubConnectionState.Connected)
            {
                return;
            }

            await ReconcileLockedAsync(_lifetime.Token, emitSnapshotFor: null, throwOnSelectedFailure: false)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MonitorTripsAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        lock (_intentLock)
        {
            if (_disposed)
            {
                return;
            }

            _monitoredTrips.Clear();
            foreach (var id in ids)
            {
                _monitoredTrips.Add(id);
            }
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (_disposed || _connection.State == HubConnectionState.Reconnecting)
            {
                return;
            }

            if (_connection.State == HubConnectionState.Disconnected)
            {
                RaiseConnectionChanged("Đang kết nối...");
                await _connection.StartAsync(linked.Token).ConfigureAwait(false);
                RaiseConnectionChanged("Đã kết nối");
            }

            await ReconcileLockedAsync(linked.Token, emitSnapshotFor: null, throwOnSelectedFailure: false)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReconcileLockedAsync(
        CancellationToken ct,
        long? emitSnapshotFor,
        bool throwOnSelectedFailure)
    {
        HashSet<long> desired;
        long[] toLeave;
        List<long> toJoin;
        lock (_intentLock)
        {
            if (_disposed)
            {
                return;
            }

            desired = [.. _monitoredTrips];
            if (_selectedTripId is long selected)
            {
                desired.Add(selected);
            }

            toLeave = _confirmedGroups.Except(desired).ToArray();
            toJoin = desired.Except(_confirmedGroups).ToList();
            if (emitSnapshotFor is long target && !toJoin.Contains(target))
            {
                toJoin.Add(target);
            }
        }

        if (_connection.State != HubConnectionState.Connected)
        {
            return;
        }

        foreach (var id in toLeave)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || _connection.State != HubConnectionState.Connected)
            {
                return;
            }

            try
            {
                await _connection.LeaveTripAsync(id, ct).ConfigureAwait(false);
                lock (_intentLock)
                {
                    _confirmedGroups.Remove(id);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Leave failed; keep confirmed state only if still connected so next reconcile retries.
            }
        }

        foreach (var id in toJoin)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || _connection.State != HubConnectionState.Connected)
            {
                return;
            }

            try
            {
                var snapshot = await _connection.JoinTripAsync(id, ct).ConfigureAwait(false);
                bool stillDesired;
                lock (_intentLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _confirmedGroups.Add(id);
                    stillDesired = _monitoredTrips.Contains(id) || _selectedTripId == id;
                }

                if (stillDesired && !_disposed)
                {
                    SnapshotReceived?.Invoke(snapshot);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (throwOnSelectedFailure && id == emitSnapshotFor)
                {
                    throw;
                }
            }
        }
    }

    private void RaiseConnectionChanged(string message)
    {
        if (!_disposed)
        {
            ConnectionChanged?.Invoke(message);
        }
    }

    private Task<string?> GetAccessTokenAsync()
    {
        if (_disposed || _lifetime.IsCancellationRequested || _refresh is null)
        {
            return Task.FromResult<string?>(null);
        }

        try
        {
            var attempted = _session.AccessToken;
            var nearExpiry = _session.AccessTokenExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1)
                && !string.IsNullOrWhiteSpace(_session.RefreshToken);
            return _refresh.GetTokenAsync(attempted, nearExpiry, _lifetime.Token);
        }
        catch (ObjectDisposedException)
        {
            return Task.FromResult<string?>(null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_intentLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _selectedTripId = null;
            _monitoredTrips.Clear();
            _confirmedGroups.Clear();
        }

        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        await _connection.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
