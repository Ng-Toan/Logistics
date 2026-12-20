using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Dashboard;
using Microsoft.Web.WebView2.Wpf;

namespace Logistics.Admin.Wpf.Views;

public partial class DashboardView : UserControl
{
    private readonly DashboardViewModel _viewModel;
    private readonly DashboardLiveServices? _live;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _ages = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromSeconds(2) };
    private CancellationTokenSource? _lifetime;
    private IDashboardRealtimeClient? _realtime;
    private MapBrowserHost? _map;
    private bool _mapAttempted;
    private HashSet<long> _joined = [];
    private bool _joining;

    public event Action? OpenTrips;
    public event Action<long>? OpenTrip;
    public event Action? CreateRequest;
    public DashboardView() : this(null, null) { }
    public DashboardView(IDashboardApiClient? api, DashboardLiveServices? live = null)
    {
        InitializeComponent();
        _live = live;
        DataContext = _viewModel = new DashboardViewModel(api);
        _viewModel.PropertyChanged += SnapshotChanged;
        Loaded += async (_, _) =>
        {
            if (_lifetime != null) return;
            var lifetime = _lifetime = new CancellationTokenSource();
            _timer.Start(); _ages.Start();
            await ReloadAsync();
        };
        _timer.Tick += async (_, _) => await ReloadAsync();
        _ages.Tick += (_, _) => _viewModel.UpdateAges();
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await ReloadAsync(); };
        Unloaded += async (_, _) =>
        {
            _timer.Stop(); _ages.Stop(); _debounce.Stop();
            var lifetime = _lifetime; _lifetime = null;
            lifetime?.Cancel(); _viewModel.Deactivate();
            _map?.Dispose(); _map = null; _mapAttempted = false; LiveMapHost.Content = null;
            var realtime = _realtime; _realtime = null; _joined = []; _joining = false;
            try { if (realtime != null) await realtime.DisposeAsync(); }
            catch (Exception) { /* Navigation must not be blocked by a disconnected hub. */ }
            finally { lifetime?.Dispose(); }
        };
    }

    private bool Current(CancellationTokenSource lifetime) => ReferenceEquals(_lifetime, lifetime) && !lifetime.IsCancellationRequested;
    private void Dispatch(CancellationTokenSource lifetime, Action action)
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() => { if (Current(lifetime)) action(); });
    }
    private async Task ReloadAsync()
    {
        var lifetime = _lifetime;
        if (lifetime == null) return;
        var token=lifetime.Token;
        await _viewModel.RefreshAsync(token);
        if (!Current(lifetime)) return;
        await SettingsRefreshInterval.ApplyAsync(_timer,token);
        if (!Current(lifetime)) return;
        await EnsureMapAsync(lifetime);
        if (!Current(lifetime) || !_viewModel.HasSnapshot || _live == null || _joining) return;
        var ids = _viewModel.LiveTrips.Select(t => t.Source.TripId).ToHashSet();
        if (_realtime == null && ids.Count == 0) { _viewModel.RealtimeStatus = "Không có chuyến để theo dõi"; return; }
        if (_realtime != null && _joined.SetEquals(ids)) return;
        _joining = true;
        try
        {
            if (_realtime == null)
            {
                var realtime = _realtime = _live.Realtime();
                realtime.LocationReceived += update => Dispatch(lifetime, () =>
                { _viewModel.ApplyLocation(update); });
                realtime.StatusReceived += update => Dispatch(lifetime, () =>
                { if (!update.IsDemo && _viewModel.LiveTrips.Any(t => t.Source.TripId == update.TripId)) ScheduleRefresh(); });
                realtime.ConnectionChanged += text => Dispatch(lifetime, () =>
                { _viewModel.RealtimeStatus = text; _joined = []; });
            }
            _viewModel.RealtimeStatus = "Đang kết nối GPS…";
            await _realtime.MonitorAsync(ids, lifetime.Token);
            if (Current(lifetime))
            { _joined = ids; _viewModel.RealtimeStatus = ids.Count == 0 ? "Không có chuyến để theo dõi" : "Đã kết nối GPS trực tiếp"; }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (Current(lifetime))
            { _joined = []; _viewModel.RealtimeStatus = "Chưa kết nối GPS trực tiếp; vẫn tải dữ liệu mỗi 30 giây."; }
        }
        finally { if (Current(lifetime)) _joining = false; }
    }
    private void ScheduleRefresh() { if (!_debounce.IsEnabled) _debounce.Start(); }
    private Task EnsureMapAsync(CancellationTokenSource lifetime)
    {
        if (_map != null || _mapAttempted) return Task.CompletedTask;
        if (!_viewModel.LiveTrips.Any(t => t.Source.Position != null))
        { MapStatus.Text = "Chưa có vị trí GPS để hiển thị."; return Task.CompletedTask; }
        return InitializeMapAsync(lifetime);
    }
    private async Task InitializeMapAsync(CancellationTokenSource lifetime)
    {
        _mapAttempted = true;
        if (_live == null) { MapStatus.Text = "Chưa thiết lập dịch vụ bản đồ."; return; }
        MapBrowserHost? host = null;
        WebView2CompositionControl? browser = null;
        try
        {
            var options = _live.MapOptions();
            // Composition participates in WPF clipping; a native HWND can paint outside the scrolled viewport.
            // Direct3D capture cannot recreate its frame pool with a zero dimension during sidebar/layout changes.
            browser = new WebView2CompositionControl { MinWidth = 1, MinHeight = 1 };
            host = new MapBrowserHost(browser, options,
                text => { if (Current(lifetime) && ReferenceEquals(_map, host)) MapStatus.Text = text; },
                _ => { },
                text => { if (Current(lifetime) && ReferenceEquals(_map, host)) MapStatus.Text = text; },
                _ => { });
            _map = host; LiveMapHost.Content = browser;
            // Force template/WinRT initialization inside this guarded path instead of a later render callback.
            browser.ApplyTemplate();
            host.SetSnapshot(_viewModel.MapSnapshot);
            await host.InitializeAsync();
        }
        catch (Exception)
        {
            host?.Dispose(); if (host == null) browser?.Dispose();
            if (Current(lifetime))
            {
                if (ReferenceEquals(_map, host)) { _map = null; LiveMapHost.Content = null; }
                MapStatus.Text = "Không khởi tạo được bản đồ. Các số liệu vẫn hoạt động; có thể khôi phục bản đồ để thử lại.";
            }
        }
    }
    private void SnapshotChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_lifetime is not { } lifetime || e.PropertyName != nameof(DashboardViewModel.MapSnapshot)) return;
        _map?.SetSnapshot(_viewModel.MapSnapshot);
        // Also covers the first position arriving through SignalR after an initially empty snapshot.
        _ = EnsureMapAsync(lifetime);
    }
    private async void RecoverMap_Click(object sender, RoutedEventArgs e)
    {
        if (_lifetime is not { } lifetime) return;
        _map?.Dispose(); _map = null; LiveMapHost.Content = null;
        await InitializeMapAsync(lifetime);
    }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await ReloadAsync();
    private void CreateRequest_Click(object sender, RoutedEventArgs e) => CreateRequest?.Invoke();
    private void OpenTrips_Click(object sender, RoutedEventArgs e) => OpenTrips?.Invoke();
    private void OpenTrip_Click(object sender, RoutedEventArgs e)
    { if (sender is Button { Tag: long id }) OpenTrip?.Invoke(id); }
    private void Alert_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DashboardAlertResponse { TripId: long id } }) OpenTrip?.Invoke(id);
        else OpenTrips?.Invoke();
    }
}
