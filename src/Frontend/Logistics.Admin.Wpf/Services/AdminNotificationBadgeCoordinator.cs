using System.Windows.Threading;

namespace Logistics.Admin.Wpf.Services;

/// <summary>
/// Coordinates Admin sidebar unread-count polling against inbox mutations and lifecycle transitions.
/// Uses monotonic lifecycleEpoch, requestSequence, and mutationGeneration so reversed polls or
/// polls spanning a mutation / stop-restart can never overwrite a newer count.
/// </summary>
public sealed class AdminNotificationBadgeCoordinator
{
    private readonly INotificationInboxApiClient _api;
    private readonly IAuthenticationSession _session;
    private readonly DispatcherTimer? _timer;
    private CancellationTokenSource? _lifetime;
    private long _lifecycleEpoch;
    private long _requestSequence;
    private long _mutationGeneration;
    private bool _running;
    private int _unreadCount;

    public event Action<int>? UnreadCountChanged;

    public int UnreadCount => _unreadCount;

    public bool IsRunning => _running;

    public AdminNotificationBadgeCoordinator(
        INotificationInboxApiClient api,
        IAuthenticationSession session,
        TimeSpan? pollInterval = null,
        bool enableTimer = true)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _session = session ?? throw new ArgumentNullException(nameof(session));

        if (enableTimer)
        {
            _timer = new DispatcherTimer
            {
                Interval = pollInterval ?? TimeSpan.FromSeconds(30)
            };
        }
    }

    public void Start()
    {
        Stop();
        _lifecycleEpoch++;
        _running = true;
        _lifetime = new CancellationTokenSource();

        if (_timer is not null)
        {
            _timer.Tick += OnTimerTick;
            _timer.Start();
        }

        _ = PollOnceAsync();
    }

    public void Stop()
    {
        _running = false;
        _lifecycleEpoch++;

        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
        }

        var cts = Interlocked.Exchange(ref _lifetime, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    public async Task PollOnceAsync()
    {
        if (!_running || !_session.IsAuthenticated || _lifetime is not { } lifetime)
        {
            return;
        }

        var epoch = _lifecycleEpoch;
        var sequence = ++_requestSequence;
        var mutationGen = _mutationGeneration;
        var token = lifetime.Token;

        try
        {
            var response = await _api.GetUnreadCountAsync(token);
            if (!_running
                || token.IsCancellationRequested
                || !_session.IsAuthenticated
                || epoch != _lifecycleEpoch
                || sequence != _requestSequence
                || mutationGen != _mutationGeneration)
            {
                return;
            }

            SetUnreadCount(response.UnreadCount);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
            // Keep existing badge count on transient poll errors.
        }
    }

    public void NotifyMutationCompleted(int unreadCount)
    {
        _mutationGeneration++;
        SetUnreadCount(Math.Max(0, unreadCount));
    }

    private async void OnTimerTick(object? sender, EventArgs e) =>
        await PollOnceAsync();

    private void SetUnreadCount(int count)
    {
        _unreadCount = count;
        UnreadCountChanged?.Invoke(count);
    }
}
