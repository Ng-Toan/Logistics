using System.Windows.Threading;

namespace Logistics.Admin.Wpf.Services;

internal sealed class StaffNotificationPolling : IDisposable
{
    private readonly DispatcherTimer timer;
    private readonly CancellationTokenSource lifetime = new();
    private Func<Task>? poll;
    private int busy;
    private bool stopped;

    public StaffNotificationPolling(TimeSpan? interval = null)
    {
        Token = lifetime.Token;
        timer = new() { Interval = interval ?? TimeSpan.FromSeconds(30) };
        timer.Tick += OnTick;
    }

    public CancellationToken Token { get; }
    public TimeSpan Interval => timer.Interval;
    public bool IsRunning => timer.IsEnabled;

    public void Start(Func<Task> callback)
    {
        if (stopped) return;
        poll = callback;
        timer.Start();
    }

    // Polling and read commands share one gate; a slow request cannot overlap a timer tick.
    public async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (stopped || Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
        try { if (!Token.IsCancellationRequested) await action(Token); }
        finally { Volatile.Write(ref busy, 0); }
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (poll is not { } callback || stopped) return;
        try { await callback(); }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (stopped) return;
        stopped = true;
        timer.Stop();
        timer.Tick -= OnTick;
        poll = null;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
