using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Logistics.Admin.Wpf.Models;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.Dashboard;
using Logistics.Contracts.Realtime;
using Wpf.Ui.Controls;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class DashboardViewModel : BaseViewModel
{
    private static readonly CultureInfo Vi = CultureInfo.GetCultureInfo("vi-VN");
    private readonly IDashboardApiClient? _api;
    private readonly TimeProvider _clock;
    private CancellationTokenSource? _requestCts;
    private bool _isLoading;
    private bool _active;
    private int _loadGeneration;
    private long _fitRevision;
    private long _gpsRevision;
    private readonly Dictionary<long, long> _gpsChanges = [];
    private HashSet<long> _mapIds = [];

    private int _selectedTrendDays = 7;
    private int _displayedTrendDays = 7;
    private int _operatingTotal;
    private DashboardPendingWorkSummary? _pendingWork;
    private bool _hasError;
    private string _errorBannerMessage = string.Empty;
    private bool _hasFinanceCaveat;
    private string _financeCaveatMessage = string.Empty;
    private string _dataStatus = "Chưa tải dữ liệu Tổng quan.";
    private string _dateDisplay = "Hôm nay";
    private string _tripsSummary = "Chưa tải danh sách chuyến.";
    private string _chartStatus = "Chưa tải giá trị hoàn tất.";
    private string _chartMaximum = string.Empty;
    private string _alertsMessage = "Chưa tải cảnh báo.";
    private string _realtimeStatus = "Chưa kết nối";
    private PointCollection _revenueChartPoints = new();

    public ObservableCollection<DashboardStat> Stats { get; } = [];
    public ObservableCollection<DashboardTripRow> Trips { get; } = [];
    public ObservableCollection<DashboardAlertResponse> Alerts { get; } = [];
    public ObservableCollection<DashboardChartDay> ChartDays { get; } = [];
    public ObservableCollection<DashboardDailyTripCount> DailyTripCounts { get; } = [];
    public ObservableCollection<DashboardTripStatusCount> TodayTripStatuses { get; } = [];
    public ObservableCollection<DashboardLiveRow> LiveTrips { get; } = [];

    public bool HasSnapshot { get; private set; }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(CanReload));
            }
        }
    }

    public bool CanReload => !IsLoading;

    public int SelectedTrendDays
    {
        get => _selectedTrendDays;
        private set
        {
            if (SetProperty(ref _selectedTrendDays, value))
            {
                OnPropertyChanged(nameof(Is7DaysSelected));
                OnPropertyChanged(nameof(Is14DaysSelected));
                OnPropertyChanged(nameof(Is30DaysSelected));
            }
        }
    }

    public int DisplayedTrendDays
    {
        get => _displayedTrendDays;
        private set => SetProperty(ref _displayedTrendDays, value);
    }

    public bool Is7DaysSelected => _selectedTrendDays == 7;
    public bool Is14DaysSelected => _selectedTrendDays == 14;
    public bool Is30DaysSelected => _selectedTrendDays == 30;

    public DashboardPendingWorkSummary? PendingWork
    {
        get => _pendingWork;
        private set
        {
            if (SetProperty(ref _pendingWork, value))
            {
                NotifyPendingWorkChanged();
            }
        }
    }

    public bool ShowInternalReviewQueues => _pendingWork?.InternalReviewEnabled == true;
    public string PendingRequestsCount => _pendingWork?.PendingReviewRequests.ToString("N0", Vi) ?? "—";
    public string PendingQuotationsCount => _pendingWork?.PendingReviewQuotations?.ToString("N0", Vi) ?? "—";
    public string PendingContractsCount => _pendingWork?.PendingReviewContracts?.ToString("N0", Vi) ?? "—";
    public string OpenIncidentsCount => _pendingWork?.OpenIncidents.ToString("N0", Vi) ?? "—";
    public int CannotContinueIncidentsCount => _pendingWork?.CannotContinueIncidents ?? 0;
    public bool HasCannotContinueIncidents => CannotContinueIncidentsCount > 0;
    public string CannotContinueLabel => CannotContinueIncidentsCount > 0
        ? $"{CannotContinueIncidentsCount} sự cố chưa xử lý không thể tiếp tục"
        : "Không có sự cố dừng chuyến";
    public string AwaitingReconciliationCount => _pendingWork?.AwaitingReconciliationTrips.ToString("N0", Vi) ?? "—";

    public bool HasRequestsPending => (_pendingWork?.PendingReviewRequests ?? 0) > 0;
    public bool HasQuotationsPending => (_pendingWork?.PendingReviewQuotations ?? 0) > 0;
    public bool HasContractsPending => (_pendingWork?.PendingReviewContracts ?? 0) > 0;
    public bool HasOpenIncidents => (_pendingWork?.OpenIncidents ?? 0) > 0;
    public bool HasReconciliationPending => (_pendingWork?.AwaitingReconciliationTrips ?? 0) > 0;

    public bool HasTodayTrips => TodayTripStatuses.Any(s => s.Count > 0);
    public bool HasOperatingTrips => Trips.Count > 0;

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public string ErrorBannerMessage
    {
        get => _errorBannerMessage;
        private set => SetProperty(ref _errorBannerMessage, value);
    }

    public bool HasFinanceCaveat
    {
        get => _hasFinanceCaveat;
        private set => SetProperty(ref _hasFinanceCaveat, value);
    }

    public string FinanceCaveatMessage
    {
        get => _financeCaveatMessage;
        private set => SetProperty(ref _financeCaveatMessage, value);
    }

    public string DataStatus
    {
        get => _dataStatus;
        private set => SetProperty(ref _dataStatus, value);
    }

    public string DateDisplay
    {
        get => _dateDisplay;
        private set => SetProperty(ref _dateDisplay, value);
    }

    public string TripsSummary
    {
        get => _tripsSummary;
        private set => SetProperty(ref _tripsSummary, value);
    }

    public string ChartStatus
    {
        get => _chartStatus;
        private set => SetProperty(ref _chartStatus, value);
    }

    public string ChartMaximum
    {
        get => _chartMaximum;
        private set => SetProperty(ref _chartMaximum, value);
    }

    public string AlertsMessage
    {
        get => _alertsMessage;
        private set => SetProperty(ref _alertsMessage, value);
    }

    public string RealtimeStatus
    {
        get => _realtimeStatus;
        set
        {
            if (SetProperty(ref _realtimeStatus, value))
            {
                OnPropertyChanged(nameof(IsRealtimeConnected));
            }
        }
    }

    public bool IsRealtimeConnected =>
        _realtimeStatus.StartsWith("Đã kết nối", StringComparison.OrdinalIgnoreCase);

    public PointCollection RevenueChartPoints
    {
        get => _revenueChartPoints;
        private set => SetProperty(ref _revenueChartPoints, value);
    }

    public string PositionSummary => HasSnapshot
        ? $"Có GPS: {LiveTrips.Count(t => t.Source.Position != null)} / {LiveTrips.Count} chuyến hiển thị · tổng đang chạy: {_operatingTotal}"
        : "Chưa tải vị trí.";

    public MapRenderSnapshot MapSnapshot => new(
        false,
        LiveTrips
            .Where(t => t.Source.Position != null)
            .Select(t =>
            {
                var source = t.Source;
                var point = source.Position!;
                return new MapRenderPoint(
                    MarkerId(source.TripId),
                    t.Name,
                    source.TripCode,
                    source.TripCode + " · " + t.SourceLabel + " · " + t.RecordedTime,
                    t.SourceLabel,
                    (double)point.Latitude,
                    (double)point.Longitude,
                    "Driver",
                    t.IsStale ? "Vị trí cũ" : "Vị trí mới",
                    false);
            })
            .ToArray(),
        null,
        null,
        0,
        null,
        0,
        SimulationMode: true,
        FitRevision: _fitRevision);

    // SimulationMode selects the existing read-only driver marker renderer, not the origin of GPS data.

    public DashboardViewModel(IDashboardApiClient? api = null, TimeProvider? clock = null)
    {
        _api = api;
        _clock = clock ?? TimeProvider.System;
        SetStats(null);
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoading || cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        return ExecuteLoadAsync(_selectedTrendDays, cancellationToken);
    }

    public Task SelectTrendDaysAsync(int days, CancellationToken cancellationToken = default)
    {
        if (days is not (7 or 14 or 30) || cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        SelectedTrendDays = days;
        CancelCurrentRequest();
        return ExecuteLoadAsync(days, cancellationToken);
    }

    private async Task ExecuteLoadAsync(int requestedDays, CancellationToken callerToken)
    {
        var generation = ++_loadGeneration;
        var gpsAtStart = _gpsRevision;
        ReplaceRequestCts(callerToken, out var requestToken);
        _active = true;
        IsLoading = true;
        DataStatus = HasSnapshot
            ? "Đang làm mới; số liệu đang hiển thị là lần tải trước."
            : "Đang tải dữ liệu tổng quan…";

        try
        {
            if (_api is null)
            {
                throw new AuthenticationApiException("Chưa thiết lập dịch vụ Tổng quan.");
            }

            var result = await _api.ReadAsync(requestedDays, requestToken);
            requestToken.ThrowIfCancellationRequested();
            if (generation != _loadGeneration)
            {
                return;
            }

            var rows = result.Trips.Select(t => new DashboardTripRow(t)).ToArray();
            SetStats(result);

            Trips.Clear();
            foreach (var row in rows)
            {
                Trips.Add(row);
            }

            OnPropertyChanged(nameof(HasOperatingTrips));

            DateDisplay = result.Date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            TripsSummary = result.OperatingTrips == 0
                ? "Không có chuyến đang thực hiện hoặc tạm dừng."
                : $"Hiển thị {rows.Length} / {result.OperatingTrips} chuyến, gồm chuyến qua ngày.";

            var insight = result.Insights;
            var actualTrendDays = insight?.TrendDays ?? requestedDays;
            DisplayedTrendDays = actualTrendDays;

            PendingWork = insight?.PendingWork;

            Alerts.Clear();
            foreach (var alert in insight?.Alerts ?? [])
            {
                Alerts.Add(alert);
            }

            AlertsMessage = insight == null
                ? "Chưa có dữ liệu cảnh báo."
                : Alerts.Count == 0
                    ? "Không có cảnh báo theo dữ liệu hiện tại."
                    : string.Empty;

            ChartDays.Clear();
            foreach (var day in insight?.DailyValues ?? [])
            {
                ChartDays.Add(new(day));
            }

            DailyTripCounts.Clear();
            foreach (var item in insight?.DailyTripCounts ?? [])
            {
                DailyTripCounts.Add(item);
            }

            TodayTripStatuses.Clear();
            foreach (var item in insight?.TodayTripStatuses ?? [])
            {
                TodayTripStatuses.Add(item);
            }

            OnPropertyChanged(nameof(HasTodayTrips));

            var max = ChartDays.Count == 0 ? 0 : ChartDays.Max(d => d.Source.Amount);
            var points = new PointCollection();
            for (var i = 0; i < ChartDays.Count; i++)
            {
                points.Add(new Point(
                    ChartDays.Count == 1 ? 350 : 700d * i / (ChartDays.Count - 1),
                    max == 0 ? 160 : 160 - (double)(ChartDays[i].Source.Amount / max) * 140));
            }

            points.Freeze();
            RevenueChartPoints = points;
            ChartMaximum = max.ToString("N0", Vi) + " đ";

            if (insight == null)
            {
                ChartStatus = "Chưa có dữ liệu giá trị hoàn tất.";
                HasFinanceCaveat = false;
                FinanceCaveatMessage = string.Empty;
            }
            else if (insight.FinanceExcluded > 0)
            {
                ChartStatus = $"{insight.FinanceExcluded} hồ sơ thiếu căn cứ; biểu đồ {actualTrendDays} ngày chỉ tính hồ sơ đủ căn cứ.";
                HasFinanceCaveat = true;
                FinanceCaveatMessage = $"Lưu ý: Có {insight.FinanceExcluded} hồ sơ chưa đủ căn cứ hoàn tất. Biểu đồ chỉ cộng các hồ sơ đủ căn cứ; chỉ tiêu hôm nay tạm ẩn cho đến khi bổ sung đầy đủ.";
            }
            else
            {
                ChartStatus = $"{actualTrendDays} ngày gần nhất · giá trị đơn đã hoàn tất theo hợp đồng và khách quen.";
                HasFinanceCaveat = false;
                FinanceCaveatMessage = string.Empty;
            }

            var old = LiveTrips.ToDictionary(t => t.Source.TripId, t => t.Source);
            LiveTrips.Clear();
            foreach (var item in insight?.LiveTrips ?? [])
            {
                var value = item;
                if (old.TryGetValue(item.TripId, out var previous)
                    && previous.Position != null
                    && previous.DriverId == item.DriverId
                    && previous.WorkStartedAt == item.WorkStartedAt
                    && (_gpsChanges.GetValueOrDefault(item.TripId) > gpsAtStart
                        || (item.Position != null && Newer(previous.Position, item.Position)))
                    && (item.Position == null || Newer(previous.Position, item.Position)))
                {
                    value = item with { Position = previous.Position };
                }

                LiveTrips.Add(new(value, _clock));
            }

            var currentIds = LiveTrips.Select(t => t.Source.TripId).ToHashSet();
            foreach (var id in _gpsChanges.Keys.Where(id => !currentIds.Contains(id)).ToArray())
            {
                _gpsChanges.Remove(id);
            }

            _operatingTotal = result.OperatingTrips;
            HasSnapshot = true;
            HasError = false;
            ErrorBannerMessage = string.Empty;
            OnPropertyChanged(nameof(HasSnapshot));
            TouchMap();
            DataStatus = $"Cập nhật lúc {result.GeneratedAt.ToOffset(TimeSpan.FromHours(7)):HH:mm:ss dd/MM/yyyy}";
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested || generation != _loadGeneration)
        {
            // Cancelled or superseded by a newer period change / view unload.
        }
        catch (Exception error)
        {
            if (generation != _loadGeneration)
            {
                return;
            }

            var message = error is AuthenticationApiException
                ? error.Message
                : "Không tải được Tổng quan. Vui lòng thử làm mới.";

            HasError = true;
            ErrorBannerMessage = HasSnapshot && _selectedTrendDays != _displayedTrendDays
                ? $"{message} Biểu đồ vẫn đang giữ dữ liệu {DisplayedTrendDays} ngày của lần tải trước."
                : message;

            DataStatus = message + (HasSnapshot
                ? " Đang hiển thị dữ liệu cũ của lần tải trước."
                : " Chưa có dữ liệu để hiển thị.");
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsLoading = false;
            }
        }
    }

    public bool ApplyLocation(DriverLocationUpdated update)
    {
        if (!_active
            || update.Latitude is < -90 or > 90
            || update.Longitude is < -180 or > 180
            || update.RecordedAt > _clock.GetUtcNow())
        {
            return false;
        }

        var row = LiveTrips.FirstOrDefault(t => t.Source.TripId == update.TripId);
        if (row == null || row.Source.DriverId != update.DriverId || update.RecordedAt < row.Source.WorkStartedAt)
        {
            return false;
        }

        var point = new DashboardGpsPoint(update.LocationId, update.Latitude, update.Longitude, update.RecordedAt, update.IsSimulated);
        if (row.Source.Position != null && !Newer(point, row.Source.Position))
        {
            return false;
        }

        LiveTrips[LiveTrips.IndexOf(row)] = new(row.Source with { Position = point }, _clock);
        _gpsChanges[update.TripId] = ++_gpsRevision;
        TouchMap();
        return true;
    }

    public void UpdateAges()
    {
        foreach (var row in LiveTrips)
        {
            row.UpdateAge();
        }

        OnPropertyChanged(nameof(MapSnapshot));
    }

    public void Deactivate()
    {
        _loadGeneration++;
        _active = false;
        CancelCurrentRequest();
        IsLoading = false;
    }

    private void ReplaceRequestCts(CancellationToken callerToken, out CancellationToken requestToken)
    {
        CancelCurrentRequest();
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        _requestCts = linkedCts;
        requestToken = linkedCts.Token;
    }

    private void CancelCurrentRequest()
    {
        var cts = Interlocked.Exchange(ref _requestCts, null);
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

    private void NotifyPendingWorkChanged()
    {
        OnPropertyChanged(nameof(ShowInternalReviewQueues));
        OnPropertyChanged(nameof(PendingRequestsCount));
        OnPropertyChanged(nameof(PendingQuotationsCount));
        OnPropertyChanged(nameof(PendingContractsCount));
        OnPropertyChanged(nameof(OpenIncidentsCount));
        OnPropertyChanged(nameof(CannotContinueIncidentsCount));
        OnPropertyChanged(nameof(HasCannotContinueIncidents));
        OnPropertyChanged(nameof(CannotContinueLabel));
        OnPropertyChanged(nameof(AwaitingReconciliationCount));
        OnPropertyChanged(nameof(HasRequestsPending));
        OnPropertyChanged(nameof(HasQuotationsPending));
        OnPropertyChanged(nameof(HasContractsPending));
        OnPropertyChanged(nameof(HasOpenIncidents));
        OnPropertyChanged(nameof(HasReconciliationPending));
    }

    private static bool Newer(DashboardGpsPoint a, DashboardGpsPoint b) =>
        a.RecordedAt > b.RecordedAt || (a.RecordedAt == b.RecordedAt && a.LocationId > b.LocationId);

    private void TouchMap()
    {
        var ids = LiveTrips.Where(t => t.Source.Position != null).Select(t => t.Source.TripId).ToHashSet();
        if (!_mapIds.SetEquals(ids))
        {
            _mapIds = ids;
            _fitRevision++;
        }

        OnPropertyChanged(nameof(MapSnapshot));
        OnPropertyChanged(nameof(PositionSummary));
    }

    private static Guid MarkerId(long id)
    {
        var bytes = new byte[16];
        BitConverter.GetBytes(id).CopyTo(bytes, 0);
        bytes[15] = 1;
        return new Guid(bytes);
    }

    private void SetStats(DashboardOperationsResponse? result)
    {
        var insight = result?.Insights;
        var completedValue = insight?.CompletedValueToday;
        Stats.Clear();
        Stats.Add(new()
        {
            Title = "Chuyến hôm nay",
            Value = result?.TripsToday.ToString("N0", Vi) ?? "—",
            SubValue = "Theo lịch xuất phát hôm nay",
            Icon = "▣",
            Symbol = SymbolRegular.VehicleTruck24,
            AccentHex = "#2563EB",
            BadgeBackgroundHex = "#EFF6FF"
        });
        Stats.Add(new()
        {
            Title = "Giá trị dịch vụ hoàn tất",
            Value = completedValue is decimal amount ? amount.ToString("N0", Vi) + " đ" : "—",
            SubValue = insight == null
                ? "Chưa tải căn cứ hoàn tất"
                : insight.FinanceExcluded > 0
                    ? $"{insight.FinanceExcluded} hồ sơ chưa đủ căn cứ"
                    : "Đơn hoàn tất hôm nay · hợp đồng & khách quen",
            Icon = "▤",
            Symbol = SymbolRegular.Money24,
            AccentHex = "#16A34A",
            BadgeBackgroundHex = "#DCFCE7"
        });
        Stats.Add(new()
        {
            Title = "Tài xế đang làm việc",
            Value = result == null
                ? "—"
                : result.WorkingDrivers.ToString("N0", Vi) + " / " + result.ActiveDrivers.ToString("N0", Vi),
            SubValue = "Đang thực hiện / đang hoạt động",
            Icon = "♙",
            Symbol = SymbolRegular.People24,
            AccentHex = "#7C3AED",
            BadgeBackgroundHex = "#F3E8FF"
        });
        Stats.Add(new()
        {
            Title = "Yêu cầu hoàn tất đúng giờ khách",
            Value = insight?.CustomerOnTimePercentage is decimal percentage
                ? percentage.ToString("0.#", Vi) + "%"
                : "—",
            SubValue = insight == null
                ? "Chưa tải kết quả giao"
                : $"{insight.OnTimeDeliveries}/{insight.EvaluatedDeliveries} yêu cầu đạt theo giờ khách · {insight.ExcludedDeliveries} thiếu dữ liệu",
            Icon = "▥",
            Symbol = SymbolRegular.Clock24,
            AccentHex = "#0891B2",
            BadgeBackgroundHex = "#CFFAFE"
        });
    }
}

public sealed record DashboardTripRow(DashboardTripResponse Source)
{
    public string TripCode => Source.TripCode;
    public string CustomerName => Source.CustomerName;
    public string DriverName => string.IsNullOrWhiteSpace(Source.DriverName) ? "Chưa có tài xế hiện hành" : Source.DriverName;
    public string Status => TripPresentation.Status(Source.Status);
    public string Progress => Source.TotalStops == 0
        ? "Chưa có điểm dừng"
        : $"{Source.ProcessedStops} / {Source.TotalStops} điểm" + (Source.SkippedStops > 0 ? $" · {Source.SkippedStops} bỏ qua" : "");
    public double ProgressValue => Source.TotalStops == 0 ? 0 : 100d * Source.ProcessedStops / Source.TotalStops;
}

public sealed record DashboardChartDay(DashboardDailyValue Source)
{
    public string Label => Source.Date.ToString("dd/MM", CultureInfo.InvariantCulture);
    public string Description => $"{Label}: {Source.Amount.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} VNĐ";
}

public sealed class DashboardLiveRow(DashboardLiveTrip source, TimeProvider clock) : BaseViewModel
{
    public DashboardLiveTrip Source { get; } = source;
    public string Name => Source.DriverName ?? Source.TripCode;
    public string SourceLabel => Source.Position == null ? "Chưa có GPS" : Source.Position.IsSimulated ? "GPS mô phỏng" : "GPS thiết bị";
    public bool IsStale => Source.Position != null && clock.GetUtcNow() - Source.Position.RecordedAt > TimeSpan.FromSeconds(Source.GpsStaleSeconds);
    public string Freshness => Source.Position == null ? "Chưa có vị trí" : IsStale ? "Vị trí đã cũ" : "Vị trí mới";
    public string RecordedTime => Source.Position?.RecordedAt.ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm:ss") ?? "—";

    public void UpdateAge()
    {
        OnPropertyChanged(nameof(Freshness));
        OnPropertyChanged(nameof(IsStale));
    }
}
