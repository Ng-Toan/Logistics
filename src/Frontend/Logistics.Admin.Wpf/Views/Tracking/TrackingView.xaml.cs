using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Realtime;

namespace Logistics.Admin.Wpf.Views.Tracking;

public partial class TrackingView : UserControl
{
    private readonly RealtimeTrackingClient _realtime;
    private long? _tripId;
    private readonly Dictionary<long, long> _latestLocationIds = [];

    public TrackingView(RealtimeTrackingClient realtime)
    {
        InitializeComponent();
        _realtime = realtime;
        _realtime.ConnectionChanged += OnConnectionChanged;
        _realtime.SnapshotReceived += OnSnapshot;
        _realtime.LocationReceived += OnLocation;
        _realtime.StatusReceived += OnStatus;
        Unloaded += async (_, _) =>
        {
            _realtime.ConnectionChanged -= OnConnectionChanged;
            _realtime.SnapshotReceived -= OnSnapshot;
            _realtime.LocationReceived -= OnLocation;
            _realtime.StatusReceived -= OnStatus;
            try { await _realtime.LeaveTripAsync(); } catch { /* Connection may already be closed. */ }
        };
    }

    private async void Follow_Click(object sender, RoutedEventArgs e)
    {
        if (!long.TryParse(TripIdBox.Text, out var tripId) || tripId <= 0)
        {
            ConnectionText.Text = "TripId không hợp lệ";
            return;
        }
        try
        {
            await _realtime.JoinTripAsync(tripId);
            _tripId = tripId;
        }
        catch (Exception ex)
        {
            ConnectionText.Text = $"Không thể theo dõi: {ex.Message}";
        }
    }

    private void OnConnectionChanged(string value) => Dispatcher.InvokeAsync(() => ConnectionText.Text = value);

    private void OnSnapshot(TripRealtimeSnapshot snapshot) => Dispatcher.InvokeAsync(() =>
    {
        _tripId = snapshot.TripId;
        if (snapshot.LastLocation is not null) RememberLocation(snapshot.TripId, snapshot.LastLocation.LocationId);
        TripText.Text = $"{snapshot.TripCode} (TripId {snapshot.TripId})";
        StatusText.Text = $"Trạng thái: {snapshot.Status}";
        LocationText.Text = snapshot.LastLocation is null
            ? "Vị trí cuối: chưa có GPS" : FormatLocation(snapshot.LastLocation);
        AddLog($"Đồng bộ lại chuyến {snapshot.TripId}");
    });

    private void OnLocation(DriverLocationUpdated update) => Dispatcher.InvokeAsync(() =>
    {
        if (update.TripId != _tripId || !RememberLocation(update.TripId, update.LocationId)) return;
        LocationText.Text = FormatLocation(update);
        AddLog($"GPS Driver {update.DriverId}: {update.Latitude}, {update.Longitude}");
    });

    private void OnStatus(TripStatusUpdated update) => Dispatcher.InvokeAsync(() =>
    {
        if (update.TripId != _tripId) return;
        StatusText.Text = $"Trạng thái: {update.Status}{(update.IsDemo ? " (demo, không đổi dữ liệu)" : "")}";
        AddLog($"Trạng thái: {update.Status}{(update.IsDemo ? " (demo)" : "")}");
    });

    private static string FormatLocation(DriverLocationUpdated update) =>
        $"Vị trí cuối: {update.Latitude}, {update.Longitude} lúc {update.RecordedAt.ToLocalTime():HH:mm:ss}";

    private bool RememberLocation(long tripId, long locationId)
    {
        if (_latestLocationIds.TryGetValue(tripId, out var latest) && locationId <= latest) return false;
        _latestLocationIds[tripId] = locationId;
        return true;
    }

    private void AddLog(string message)
    {
        EventLog.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
        if (EventLog.Items.Count > 100) EventLog.Items.RemoveAt(100);
    }
}
