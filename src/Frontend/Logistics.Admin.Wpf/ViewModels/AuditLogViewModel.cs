using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.AuditLogs;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed record AuditFilterOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record AuditLogRowItem(AuditLogSummaryItem Source)
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    public long Id => Source.Id;
    public string TimestampText => Source.CreatedAt.ToOffset(VietnamOffset).ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture);
    public string ActorLabel => AuditLogLabels.ActorType(Source.ActorType);
    public string ActorDisplay => string.IsNullOrWhiteSpace(Source.ActorUsername)
        ? ActorLabel
        : $"{ActorLabel} ({Source.ActorUsername})";
    public string ActionLabel => AuditLogLabels.Action(Source.Action);
    public string EntityLabel => Source.EntityId.HasValue
        ? $"{AuditLogLabels.EntityType(Source.EntityType)} #{Source.EntityId.Value}"
        : AuditLogLabels.EntityType(Source.EntityType);
    public string Description => Source.Description;
    public string MetadataIndicator => Source.HasMetadata ? "Có" : "—";
    public bool HasMetadata => Source.HasMetadata;
}

public sealed record AuditLogDetailDisplay(AuditLogDetailResponse Source)
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    public string TimestampText => Source.CreatedAt.ToOffset(VietnamOffset).ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture);
    public string ActorDisplay => string.IsNullOrWhiteSpace(Source.ActorUsername)
        ? AuditLogLabels.ActorType(Source.ActorType)
        : $"{AuditLogLabels.ActorType(Source.ActorType)} ({Source.ActorUsername})";
    public string ActionLabel => AuditLogLabels.Action(Source.Action);
    public string ActionCode => Source.Action;
    public string EntityDisplay => Source.EntityId.HasValue
        ? $"{AuditLogLabels.EntityType(Source.EntityType)} #{Source.EntityId.Value}"
        : AuditLogLabels.EntityType(Source.EntityType);
    public string Description => Source.Description;
    public string ReasonText => string.IsNullOrWhiteSpace(Source.Reason) ? "Không có" : Source.Reason;
    public string CorrelationIdText => string.IsNullOrWhiteSpace(Source.CorrelationId) ? "—" : Source.CorrelationId;
    public string IpAddressText => string.IsNullOrWhiteSpace(Source.IpAddress) ? "—" : Source.IpAddress;
    public string UserAgentText => string.IsNullOrWhiteSpace(Source.UserAgent) ? "—" : Source.UserAgent;
    public string MetadataText => string.IsNullOrWhiteSpace(Source.MetadataJson)
        ? "Không có dữ liệu chi tiết bổ sung."
        : Source.MetadataJson;
}

public static class AuditLogLabels
{
    public static string ActorType(string? code) => code?.ToUpperInvariant() switch
    {
        "ADMIN" => "Quản trị viên",
        "STAFF" => "Nhân viên",
        "DRIVER" => "Tài xế",
        "SYSTEM" => "Hệ thống",
        "CUSTOMER_EMAIL" => "Email khách hàng",
        _ => code ?? "Không xác định"
    };

    public static string Action(string? code) => code?.ToUpperInvariant() switch
    {
        "DRIVER_CREATED" => "Tạo tài xế",
        "DRIVER_UPDATED" => "Cập nhật tài xế",
        "DRIVER_ACCOUNT_LOCKED" => "Khóa tài khoản tài xế",
        "DRIVER_ACCOUNT_UNLOCKED" => "Mở khóa tài khoản tài xế",
        "SCHEDULE_CREATED" => "Tạo lịch nháp",
        "SCHEDULE_PUBLISHED" => "Công bố lịch làm việc",
        "SCHEDULE_ENTRY_ADDED" => "Thêm ca / ngày nghỉ",
        "SCHEDULE_ENTRY_UPDATED" => "Cập nhật ca / ngày nghỉ",
        "SCHEDULE_ENTRY_DELETED" => "Xóa ca / ngày nghỉ",
        "SCHEDULE_DAY_OFF_ADDED" => "Thêm ngày nghỉ lễ",
        "SETTINGS_UPDATED" => "Cập nhật cấu hình",
        "LOGIN" => "Đăng nhập",
        "LOGOUT" => "Đăng xuất",
        "PASSWORD_CHANGED" => "Đổi mật khẩu",
        "CONTRACT_SIGNED" => "Ký hợp đồng",
        "CONTRACT_CREATED" => "Tạo hợp đồng",
        "QUOTATION_SENT" => "Gửi báo giá",
        "TRIP_STARTED" => "Bắt đầu chuyến",
        "TRIP_COMPLETED" => "Hoàn tất chuyến",
        _ => string.IsNullOrWhiteSpace(code) ? "Khác" : code.Replace('_', ' ')
    };

    public static string EntityType(string? code) => code?.ToUpperInvariant() switch
    {
        "WORK_SCHEDULE" => "Lịch làm việc",
        "WORK_SCHEDULE_ENTRY" => "Mục lịch",
        "DRIVER" => "Tài xế",
        "STAFF" => "Nhân viên",
        "ACCOUNT" => "Tài khoản",
        "CUSTOMER" => "Khách hàng",
        "TRANSPORT_REQUEST" => "Yêu cầu vận chuyển",
        "QUOTATION" => "Báo giá",
        "CONTRACT" => "Hợp đồng",
        "TRIP" => "Chuyến",
        "INCIDENT" => "Sự cố",
        "SYSTEM_SETTING" => "Cấu hình hệ thống",
        "PAYROLL" => "Bảng lương tài xế",
        "NOTIFICATION" => "Thông báo",
        _ => string.IsNullOrWhiteSpace(code) ? "Hệ thống" : code.Replace('_', ' ')
    };
}

public sealed class AuditLogViewModel : INotifyPropertyChanged
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private readonly IAuditLogApiClient _apiClient;
    private readonly TimeProvider _clock;
    private CancellationTokenSource? _listCts;
    private CancellationTokenSource? _detailCts;
    private long _listGeneration;
    private long _detailGeneration;
    private bool _deactivated;
    private bool _suppressFilterInvalidation;

    private DateTime? _fromDate;
    private DateTime? _toDate;
    private string _selectedActorType = string.Empty;
    private string _selectedAction = string.Empty;
    private string _selectedEntityType = string.Empty;
    private string _searchText = string.Empty;
    private int _currentPage = 1;
    private int _totalPages = 1;
    private int _totalCount;
    private bool _isLoading;
    private bool _isLoadingDetail;
    private string _errorMessage = string.Empty;
    private string _detailError = string.Empty;
    private AuditLogRowItem? _selectedItem;
    private AuditLogDetailDisplay? _detail;

    public AuditLogViewModel(IAuditLogApiClient apiClient, TimeProvider? clock = null)
    {
        _apiClient = apiClient;
        _clock = clock ?? TimeProvider.System;

        ActorTypeOptions =
        [
            new AuditFilterOption(string.Empty, "Tất cả tác nhân"),
            new AuditFilterOption("ADMIN", "Quản trị viên"),
            new AuditFilterOption("STAFF", "Nhân viên"),
            new AuditFilterOption("DRIVER", "Tài xế"),
            new AuditFilterOption("SYSTEM", "Hệ thống"),
            new AuditFilterOption("CUSTOMER_EMAIL", "Email khách hàng")
        ];

        ActionOptions.Add(new AuditFilterOption(string.Empty, "Tất cả hành động"));
        EntityTypeOptions.Add(new AuditFilterOption(string.Empty, "Tất cả đối tượng"));

        ApplyDefaultDates();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<AuditLogRowItem> Items { get; } = [];
    public IReadOnlyList<AuditFilterOption> ActorTypeOptions { get; }
    public ObservableCollection<AuditFilterOption> ActionOptions { get; } = [];
    public ObservableCollection<AuditFilterOption> EntityTypeOptions { get; } = [];

    public DateTime? FromDate
    {
        get => _fromDate;
        set
        {
            if (SetField(ref _fromDate, value))
            {
                InvalidateDetail();
            }
        }
    }

    public DateTime? ToDate
    {
        get => _toDate;
        set
        {
            if (SetField(ref _toDate, value))
            {
                InvalidateDetail();
            }
        }
    }

    public string SelectedActorType
    {
        get => _selectedActorType;
        set
        {
            if (SetField(ref _selectedActorType, value ?? string.Empty))
            {
                InvalidateDetail();
            }
        }
    }

    public string SelectedAction
    {
        get => _selectedAction;
        set
        {
            if (SetField(ref _selectedAction, value ?? string.Empty))
            {
                InvalidateDetail();
            }
        }
    }

    public string SelectedEntityType
    {
        get => _selectedEntityType;
        set
        {
            if (SetField(ref _selectedEntityType, value ?? string.Empty))
            {
                InvalidateDetail();
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetField(ref _searchText, value ?? string.Empty))
            {
                InvalidateDetail();
            }
        }
    }

    public int CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (SetField(ref _currentPage, value))
            {
                OnPropertyChanged(nameof(PaginationText));
                OnPropertyChanged(nameof(CanGoPrevious));
                OnPropertyChanged(nameof(CanGoNext));
            }
        }
    }

    public int TotalPages
    {
        get => _totalPages;
        private set
        {
            if (SetField(ref _totalPages, value))
            {
                OnPropertyChanged(nameof(PaginationText));
                OnPropertyChanged(nameof(CanGoNext));
            }
        }
    }

    public int TotalCount
    {
        get => _totalCount;
        private set
        {
            if (SetField(ref _totalCount, value))
            {
                OnPropertyChanged(nameof(PaginationText));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetField(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(CanGoPrevious));
                OnPropertyChanged(nameof(CanGoNext));
            }
        }
    }

    public bool IsLoadingDetail
    {
        get => _isLoadingDetail;
        private set => SetField(ref _isLoadingDetail, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetField(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    public string DetailError
    {
        get => _detailError;
        private set
        {
            if (SetField(ref _detailError, value))
            {
                OnPropertyChanged(nameof(HasDetailError));
            }
        }
    }

    public AuditLogRowItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetField(ref _selectedItem, value))
            {
                OnPropertyChanged(nameof(HasSelection));
            }
        }
    }

    public AuditLogDetailDisplay? Detail
    {
        get => _detail;
        private set
        {
            if (SetField(ref _detail, value))
            {
                OnPropertyChanged(nameof(HasDetail));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasDetailError => !string.IsNullOrEmpty(DetailError);
    public bool HasSelection => SelectedItem is not null;
    public bool HasDetail => Detail is not null;
    public bool IsEmpty => !IsLoading && !HasError && TotalCount == 0;
    public bool CanGoPrevious => !IsLoading && CurrentPage > 1;
    public bool CanGoNext => !IsLoading && CurrentPage < TotalPages;
    public string PaginationText => $"Trang {CurrentPage} / {TotalPages} · Tổng {TotalCount:N0} bản ghi";

    public async Task LoadAsync(int? targetPage = null)
    {
        if (_deactivated)
        {
            return;
        }

        if (FromDate.HasValue != ToDate.HasValue)
        {
            ErrorMessage = "Vui lòng chọn cả ngày bắt đầu và ngày kết thúc.";
            InvalidateDetail();
            return;
        }

        if (FromDate.HasValue && ToDate.HasValue && FromDate.Value.Date > ToDate.Value.Date)
        {
            ErrorMessage = "Ngày bắt đầu không được sau ngày kết thúc.";
            InvalidateDetail();
            return;
        }

        var nextListCts = new CancellationTokenSource();
        var previousListCts = Interlocked.Exchange(ref _listCts, nextListCts);
        previousListCts?.Cancel();
        previousListCts?.Dispose();

        var generation = Interlocked.Increment(ref _listGeneration);
        InvalidateDetail(force: true);

        IsLoading = true;
        ErrorMessage = string.Empty;

        var query = new AuditLogQuery(
            FromDate.HasValue ? DateOnly.FromDateTime(FromDate.Value.Date) : null,
            ToDate.HasValue ? DateOnly.FromDateTime(ToDate.Value.Date) : null,
            string.IsNullOrWhiteSpace(SelectedActorType) ? null : SelectedActorType,
            string.IsNullOrWhiteSpace(SelectedAction) ? null : SelectedAction,
            string.IsNullOrWhiteSpace(SelectedEntityType) ? null : SelectedEntityType,
            string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
            Page: Math.Max(1, targetPage ?? CurrentPage),
            PageSize: AuditLogQueryConstants.DefaultPageSize);

        try
        {
            var response = await _apiClient.GetLogsAsync(query, nextListCts.Token);
            if (_deactivated || generation != Volatile.Read(ref _listGeneration) || nextListCts.IsCancellationRequested)
            {
                return;
            }

            Items.Clear();
            foreach (var item in response.Items)
            {
                Items.Add(new AuditLogRowItem(item));
            }

            CurrentPage = response.Page;
            TotalPages = response.TotalPages;
            TotalCount = response.Total;

            _suppressFilterInvalidation = true;
            try
            {
                SyncOptions(ActionOptions, response.AvailableActions, "Tất cả hành động", AuditLogLabels.Action, ref _selectedAction, nameof(SelectedAction));
                SyncOptions(EntityTypeOptions, response.AvailableEntityTypes, "Tất cả đối tượng", AuditLogLabels.EntityType, ref _selectedEntityType, nameof(SelectedEntityType));
            }
            finally
            {
                _suppressFilterInvalidation = false;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded or deactivated.
        }
        catch (AuthenticationApiException ex)
        {
            if (_deactivated || generation != Volatile.Read(ref _listGeneration))
            {
                return;
            }

            ErrorMessage = ex.Message;
        }
        catch (Exception)
        {
            if (_deactivated || generation != Volatile.Read(ref _listGeneration))
            {
                return;
            }

            ErrorMessage = "Không thể tải nhật ký hệ thống. Vui lòng thử lại.";
        }
        finally
        {
            if (!_deactivated && generation == Volatile.Read(ref _listGeneration))
            {
                IsLoading = false;
            }
        }
    }

    public async Task SelectRowAsync(AuditLogRowItem? row)
    {
        if (_deactivated)
        {
            return;
        }

        SelectedItem = row;
        if (row is null)
        {
            InvalidateDetail(force: true);
            return;
        }

        var nextDetailCts = new CancellationTokenSource();
        var previousDetailCts = Interlocked.Exchange(ref _detailCts, nextDetailCts);
        previousDetailCts?.Cancel();
        previousDetailCts?.Dispose();

        var generation = Interlocked.Increment(ref _detailGeneration);
        Detail = null;
        DetailError = string.Empty;
        IsLoadingDetail = true;

        try
        {
            var response = await _apiClient.GetDetailAsync(row.Id, nextDetailCts.Token);
            if (_deactivated || generation != Volatile.Read(ref _detailGeneration) || nextDetailCts.IsCancellationRequested)
            {
                return;
            }

            Detail = new AuditLogDetailDisplay(response);
        }
        catch (OperationCanceledException)
        {
            // Superseded or deactivated.
        }
        catch (AuthenticationApiException ex)
        {
            if (_deactivated || generation != Volatile.Read(ref _detailGeneration))
            {
                return;
            }

            DetailError = ex.Message;
        }
        catch (Exception)
        {
            if (_deactivated || generation != Volatile.Read(ref _detailGeneration))
            {
                return;
            }

            DetailError = "Không thể tải chi tiết bản ghi nhật ký.";
        }
        finally
        {
            if (!_deactivated && generation == Volatile.Read(ref _detailGeneration))
            {
                IsLoadingDetail = false;
            }
        }
    }

    public async Task ResetFiltersAsync()
    {
        _suppressFilterInvalidation = true;
        try
        {
            ApplyDefaultDates();
            _selectedActorType = string.Empty;
            _selectedAction = string.Empty;
            _selectedEntityType = string.Empty;
            _searchText = string.Empty;
            OnPropertyChanged(nameof(FromDate));
            OnPropertyChanged(nameof(ToDate));
            OnPropertyChanged(nameof(SelectedActorType));
            OnPropertyChanged(nameof(SelectedAction));
            OnPropertyChanged(nameof(SelectedEntityType));
            OnPropertyChanged(nameof(SearchText));
        }
        finally
        {
            _suppressFilterInvalidation = false;
        }

        await LoadAsync(targetPage: 1);
    }

    public Task PreviousPageAsync() => CanGoPrevious ? LoadAsync(CurrentPage - 1) : Task.CompletedTask;

    public Task NextPageAsync() => CanGoNext ? LoadAsync(CurrentPage + 1) : Task.CompletedTask;

    public void Deactivate()
    {
        _deactivated = true;
        Interlocked.Increment(ref _listGeneration);
        Interlocked.Increment(ref _detailGeneration);

        var listCts = Interlocked.Exchange(ref _listCts, null);
        listCts?.Cancel();
        listCts?.Dispose();

        var detailCts = Interlocked.Exchange(ref _detailCts, null);
        detailCts?.Cancel();
        detailCts?.Dispose();

        IsLoading = false;
        IsLoadingDetail = false;
    }

    public void ClearSessionData()
    {
        Deactivate();
        Items.Clear();
        SelectedItem = null;
        Detail = null;
        ErrorMessage = string.Empty;
        DetailError = string.Empty;
        CurrentPage = 1;
        TotalPages = 1;
        TotalCount = 0;

        ActionOptions.Clear();
        ActionOptions.Add(new AuditFilterOption(string.Empty, "Tất cả hành động"));
        EntityTypeOptions.Clear();
        EntityTypeOptions.Add(new AuditFilterOption(string.Empty, "Tất cả đối tượng"));
    }

    private void InvalidateDetail(bool force = false)
    {
        if (!force && _suppressFilterInvalidation)
        {
            return;
        }

        Interlocked.Increment(ref _detailGeneration);
        var previousDetailCts = Interlocked.Exchange(ref _detailCts, null);
        previousDetailCts?.Cancel();
        previousDetailCts?.Dispose();

        IsLoadingDetail = false;
        SelectedItem = null;
        Detail = null;
        DetailError = string.Empty;
    }

    private void ApplyDefaultDates()
    {
        var todayVn = DateOnly.FromDateTime(_clock.GetUtcNow().ToOffset(VietnamOffset).DateTime);
        _toDate = todayVn.ToDateTime(TimeOnly.MinValue);
        _fromDate = todayVn.AddDays(-(AuditLogQueryConstants.DefaultWindowDays - 1)).ToDateTime(TimeOnly.MinValue);
    }

    private void SyncOptions(
        ObservableCollection<AuditFilterOption> collection,
        IReadOnlyList<string> values,
        string allLabel,
        Func<string, string> labeler,
        ref string selectedField,
        string propertyName)
    {
        var current = selectedField;
        collection.Clear();
        collection.Add(new AuditFilterOption(string.Empty, allLabel));
        foreach (var value in values)
        {
            collection.Add(new AuditFilterOption(value, labeler(value)));
        }

        var matchingValue = !string.IsNullOrEmpty(current)
            ? values.FirstOrDefault(v => string.Equals(v, current, StringComparison.OrdinalIgnoreCase))
            : null;
        if (!string.IsNullOrEmpty(current) && matchingValue is null)
        {
            collection.Add(new AuditFilterOption(current, labeler(current)));
            matchingValue = current;
        }

        selectedField = matchingValue ?? string.Empty;
        OnPropertyChanged(propertyName);
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
