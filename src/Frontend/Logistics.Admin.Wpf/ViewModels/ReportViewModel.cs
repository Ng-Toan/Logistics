using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Reports;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed record ReportFilterOption<T>(T Value, string Label);

public sealed class ReportViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private readonly IReportApiClient _apiClient;
    private readonly TimeProvider _clock;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _exportCts;
    private long _loadOperationId;
    private long _exportOperationId;
    private bool _disposed;

    private DateOnly _editFromDate;
    private DateOnly _editToDate;
    private string _editGroupBy = ReportFilterConstants.GroupByDay;
    private string _editOrderChannel = ReportFilterConstants.ChannelAll;
    private long? _editOperationsDriverId;
    private ReportFilterOption<long?>? _selectedDriverOption;

    private ReportQuery _appliedQuery;
    private ReportSnapshot? _snapshot;
    private bool _isLoading;
    private bool _isExporting;
    private bool _exportIsIndeterminate;
    private double _exportProgressPercent;
    private string _exportStatusMessage = string.Empty;
    private string? _errorMessage;
    private string? _statusMessage;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ReportViewModel(IReportApiClient apiClient, TimeProvider? clock = null)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _clock = clock ?? TimeProvider.System;

        var today = DateOnly.FromDateTime(_clock.GetUtcNow().ToOffset(VietnamOffset).DateTime);
        var monthStart = new DateOnly(today.Year, today.Month, 1);

        _editFromDate = monthStart;
        _editToDate = today;
        _appliedQuery = new ReportQuery(monthStart, today, _editGroupBy, _editOrderChannel, null);

        var defaultDriver = new ReportFilterOption<long?>(null, "Tất cả tài xế");
        DriverOptions.Add(defaultDriver);
        _selectedDriverOption = defaultDriver;
    }

    public IReadOnlyList<ReportFilterOption<string>> GroupByOptions { get; } =
    [
        new(ReportFilterConstants.GroupByDay, "Theo ngày"),
        new(ReportFilterConstants.GroupByWeek, "Theo tuần"),
        new(ReportFilterConstants.GroupByMonth, "Theo tháng")
    ];

    public IReadOnlyList<ReportFilterOption<string>> ChannelOptions { get; } =
    [
        new(ReportFilterConstants.ChannelAll, "Tất cả kênh"),
        new(ReportFilterConstants.ChannelStandard, "Hợp đồng thường"),
        new(ReportFilterConstants.ChannelRegular, "Khách quen")
    ];

    public ObservableCollection<ReportFilterOption<long?>> DriverOptions { get; } = [];

    public DateOnly EditFromDate
    {
        get => _editFromDate;
        set
        {
            if (SetField(ref _editFromDate, value))
            {
                OnPropertyChanged(nameof(HasUnappliedFilterChanges));
            }
        }
    }

    public DateOnly EditToDate
    {
        get => _editToDate;
        set
        {
            if (SetField(ref _editToDate, value))
            {
                OnPropertyChanged(nameof(HasUnappliedFilterChanges));
            }
        }
    }

    public string EditGroupBy
    {
        get => _editGroupBy;
        set
        {
            if (SetField(ref _editGroupBy, value))
            {
                OnPropertyChanged(nameof(HasUnappliedFilterChanges));
            }
        }
    }

    public string EditOrderChannel
    {
        get => _editOrderChannel;
        set
        {
            if (SetField(ref _editOrderChannel, value))
            {
                OnPropertyChanged(nameof(HasUnappliedFilterChanges));
            }
        }
    }

    public long? EditOperationsDriverId
    {
        get => _editOperationsDriverId;
        set
        {
            if (SetField(ref _editOperationsDriverId, value))
            {
                var matching = DriverOptions.FirstOrDefault(o => o.Value == value)
                    ?? DriverOptions.FirstOrDefault();
                if (!ReferenceEquals(_selectedDriverOption, matching))
                {
                    _selectedDriverOption = matching;
                    OnPropertyChanged(nameof(SelectedDriverOption));
                }

                OnPropertyChanged(nameof(HasUnappliedFilterChanges));
            }
        }
    }

    public ReportFilterOption<long?>? SelectedDriverOption
    {
        get => _selectedDriverOption;
        set
        {
            if (value is null)
            {
                return;
            }

            if (SetField(ref _selectedDriverOption, value))
            {
                if (_editOperationsDriverId != value.Value)
                {
                    _editOperationsDriverId = value.Value;
                    OnPropertyChanged(nameof(EditOperationsDriverId));
                    OnPropertyChanged(nameof(HasUnappliedFilterChanges));
                }
            }
        }
    }

    public ReportQuery AppliedQuery
    {
        get => _appliedQuery;
        private set
        {
            if (SetField(ref _appliedQuery, value))
            {
                OnPropertyChanged(nameof(HasUnappliedFilterChanges));
            }
        }
    }

    public bool HasUnappliedFilterChanges =>
        _editFromDate != _appliedQuery.FromDate
        || _editToDate != _appliedQuery.ToDate
        || !string.Equals(_editGroupBy, _appliedQuery.GroupBy, StringComparison.Ordinal)
        || !string.Equals(_editOrderChannel, _appliedQuery.OrderChannel, StringComparison.Ordinal)
        || _editOperationsDriverId != _appliedQuery.OperationsDriverId;

    public string FreshExportNotice =>
        "Tệp xuất luôn được tổng hợp mới từ máy chủ theo bộ lọc đã áp dụng.";

    public ReportSnapshot? Snapshot
    {
        get => _snapshot;
        private set => SetField(ref _snapshot, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetField(ref _isLoading, value);
    }

    public bool IsExporting
    {
        get => _isExporting;
        private set => SetField(ref _isExporting, value);
    }

    public bool ExportIsIndeterminate
    {
        get => _exportIsIndeterminate;
        private set => SetField(ref _exportIsIndeterminate, value);
    }

    public double ExportProgressPercent
    {
        get => _exportProgressPercent;
        private set => SetField(ref _exportProgressPercent, value);
    }

    public string ExportStatusMessage
    {
        get => _exportStatusMessage;
        private set => SetField(ref _exportStatusMessage, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => SetField(ref _errorMessage, value);
    }

    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public void ApplyPresetRange(string preset)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().ToOffset(VietnamOffset).DateTime);
        var (from, to) = preset switch
        {
            ReportFilterConstants.PresetLast7Days => (today.AddDays(-6), today),
            ReportFilterConstants.PresetThisMonth => (new DateOnly(today.Year, today.Month, 1), today),
            ReportFilterConstants.PresetLastMonth => GetLastMonth(today),
            ReportFilterConstants.PresetThisQuarter => (GetQuarterStart(today), today),
            ReportFilterConstants.PresetThisYear => (new DateOnly(today.Year, 1, 1), today),
            _ => (_editFromDate, _editToDate)
        };

        EditFromDate = from;
        EditToDate = to;
    }

    public async Task LoadDriversAsync(IDriverApiClient driverApiClient, CancellationToken cancellationToken = default)
    {
        try
        {
            var drivers = await driverApiClient.GetDriversAsync(cancellationToken);
            if (_disposed)
            {
                return;
            }

            var selected = EditOperationsDriverId;
            DriverOptions.Clear();
            var defaultOption = new ReportFilterOption<long?>(null, "Tất cả tài xế");
            DriverOptions.Add(defaultOption);
            foreach (var driver in drivers.OrderBy(d => d.FullName).ThenBy(d => d.Id))
            {
                DriverOptions.Add(new ReportFilterOption<long?>(driver.Id, $"{driver.DriverCode} - {driver.FullName}"));
            }

            var matched = DriverOptions.FirstOrDefault(o => o.Value == selected) ?? defaultOption;
            _selectedDriverOption = matched;
            OnPropertyChanged(nameof(SelectedDriverOption));

            if (selected.HasValue && matched.Value != selected)
            {
                EditOperationsDriverId = null;
            }
        }
        catch
        {
            // Keep default "Tất cả tài xế" option if driver list temporarily fails.
        }
    }

    public Task ApplyFiltersAsync()
    {
        var candidate = new ReportQuery(
            EditFromDate,
            EditToDate,
            EditGroupBy,
            EditOrderChannel,
            EditOperationsDriverId);

        var validationError = ValidateLocal(candidate);
        if (validationError is not null)
        {
            ErrorMessage = validationError;
            return Task.CompletedTask;
        }

        return LoadQueryAsync(candidate);
    }

    public Task RefreshAsync() => LoadQueryAsync(AppliedQuery);

    public async Task<bool> ExportAsync(string format, string destinationPath)
    {
        if (_disposed)
        {
            return false;
        }

        CancelExportInternal();
        var opId = ++_exportOperationId;
        var cts = new CancellationTokenSource();
        _exportCts = cts;

        IsExporting = true;
        ExportIsIndeterminate = true;
        ExportProgressPercent = 0;
        ExportStatusMessage = "Đang chuẩn bị báo cáo trên máy chủ...";
        ErrorMessage = null;

        var progress = new GuardedProgress(report =>
        {
            if (_disposed || opId != _exportOperationId)
            {
                return;
            }

            ExportIsIndeterminate = report.IsIndeterminate;
            ExportProgressPercent = report.Percent ?? 0;
            ExportStatusMessage = report.Message;
        });

        try
        {
            // Always export using AppliedQuery so downloaded file matches the currently displayed report filter.
            await _apiClient.DownloadExportToFileAsync(
                AppliedQuery,
                format,
                destinationPath,
                progress,
                cts.Token);

            if (_disposed || opId != _exportOperationId)
            {
                return false;
            }

            StatusMessage = $"Đã xuất tệp thành công ({FreshExportNotice})";
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && opId == _exportOperationId)
            {
                ExportStatusMessage = "Đã hủy xuất báo cáo.";
            }

            return false;
        }
        catch (Exception ex)
        {
            if (!_disposed && opId == _exportOperationId)
            {
                ErrorMessage = ex is AuthenticationApiException apiEx
                    ? apiEx.Message
                    : "Không thể xuất báo cáo. Vui lòng thử lại.";
                ExportStatusMessage = string.Empty;
            }

            return false;
        }
        finally
        {
            if (ReferenceEquals(_exportCts, cts))
            {
                _exportCts = null;
            }

            cts.Dispose();

            if (!_disposed && opId == _exportOperationId)
            {
                IsExporting = false;
                ExportIsIndeterminate = false;
            }
        }
    }

    public void CancelExport()
    {
        _exportOperationId++;
        CancelExportInternal();
        if (!_disposed)
        {
            IsExporting = false;
            ExportIsIndeterminate = false;
            ExportStatusMessage = "Đã hủy xuất báo cáo.";
        }
    }

    public void ClearExportStatus()
    {
        if (!_disposed && !IsExporting)
        {
            ExportStatusMessage = string.Empty;
            ExportProgressPercent = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _loadOperationId++;
        _exportOperationId++;

        CancelLoadInternal();
        CancelExportInternal();
    }

    private async Task LoadQueryAsync(ReportQuery query)
    {
        if (_disposed)
        {
            return;
        }

        CancelLoadInternal();
        var opId = ++_loadOperationId;
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;

        try
        {
            var snapshot = await _apiClient.GetSummaryAsync(query, cts.Token);
            if (_disposed || opId != _loadOperationId)
            {
                return;
            }

            Snapshot = snapshot;
            AppliedQuery = snapshot.EffectiveQuery;
            StatusMessage = $"Cập nhật lúc {snapshot.GeneratedAtUtc.ToOffset(VietnamOffset):HH:mm:ss dd/MM/yyyy}";
        }
        catch (OperationCanceledException)
        {
            // Superseded or navigated away.
        }
        catch (Exception ex)
        {
            if (!_disposed && opId == _loadOperationId)
            {
                ErrorMessage = ex is AuthenticationApiException apiEx
                    ? apiEx.Message
                    : "Không thể tải báo cáo thống kê. Vui lòng thử lại.";
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
            }

            cts.Dispose();

            if (!_disposed && opId == _loadOperationId)
            {
                IsLoading = false;
            }
        }
    }

    private static string? ValidateLocal(ReportQuery query)
    {
        if (query.FromDate < ReportFilterConstants.MinSupportedDate
            || query.FromDate > ReportFilterConstants.MaxSupportedDate
            || query.ToDate < ReportFilterConstants.MinSupportedDate
            || query.ToDate > ReportFilterConstants.MaxSupportedDate)
        {
            return $"Ngày báo cáo phải trong khoảng {ReportFilterConstants.MinSupportedDate:dd/MM/yyyy} – {ReportFilterConstants.MaxSupportedDate:dd/MM/yyyy}.";
        }

        if (query.FromDate > query.ToDate)
        {
            return "Từ ngày phải nhỏ hơn hoặc bằng Đến ngày.";
        }

        if (query.ToDate.DayNumber - query.FromDate.DayNumber + 1 > ReportFilterConstants.MaxInclusiveDays)
        {
            return $"Khoảng thời gian báo cáo tối đa là {ReportFilterConstants.MaxInclusiveDays} ngày.";
        }

        return null;
    }

    private static (DateOnly From, DateOnly To) GetLastMonth(DateOnly today)
    {
        var first = new DateOnly(today.Year, today.Month, 1);
        return (first.AddMonths(-1), first.AddDays(-1));
    }

    private static DateOnly GetQuarterStart(DateOnly today)
    {
        var month = ((today.Month - 1) / 3) * 3 + 1;
        return new DateOnly(today.Year, month, 1);
    }

    private void CancelLoadInternal()
    {
        var cts = Interlocked.Exchange(ref _loadCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void CancelExportInternal()
    {
        var cts = Interlocked.Exchange(ref _exportCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private sealed class GuardedProgress(Action<ReportExportProgress> handler) : IProgress<ReportExportProgress>
    {
        public void Report(ReportExportProgress value) => handler(value);
    }
}
