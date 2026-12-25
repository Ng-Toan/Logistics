using System.Collections.ObjectModel;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Notifications;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed record NotificationFilter(string Code, string Name);

public sealed record NotificationRow(NotificationFeedItem Source)
{
    public string Context => Source.TripCode + (string.IsNullOrWhiteSpace(Source.DriverName) ? "" : " · " + Source.DriverName);

    public string Category => Source.Kind switch
    {
        NotificationKinds.Assignment => "Phân công",
        NotificationKinds.WaitingAssignment => "Chờ phân công",
        NotificationKinds.OverdueDelivery => "Quá hạn giao",
        NotificationKinds.StaleGps => "GPS đã cũ",
        NotificationKinds.MissingGps => "Chưa có GPS",
        _ => "Thông báo"
    };

    public string TimeDisplay => (Source.Kind switch
    {
        NotificationKinds.Assignment => "Phân công lúc",
        NotificationKinds.WaitingAssignment => "Dự kiến bắt đầu",
        NotificationKinds.OverdueDelivery => "Hạn giao",
        NotificationKinds.StaleGps => "Vị trí cuối",
        NotificationKinds.MissingGps => "Bắt đầu công việc",
        _ => "Mốc dữ liệu"
    }) + $": {Source.BasisAt.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm:ss} (UTC+7)";

    public string GpsSource => Source.Kind != NotificationKinds.StaleGps
        ? ""
        : Source.IsSimulated
            ? "GPS mô phỏng"
            : "GPS thiết bị";
}

public sealed class NotificationInboxRow(NotificationInboxItem source) : BaseViewModel
{
    private NotificationInboxItem _source = source;

    public NotificationInboxItem Source
    {
        get => _source;
        private set
        {
            if (SetProperty(ref _source, value))
            {
                OnPropertyChanged(nameof(IsRead));
                OnPropertyChanged(nameof(ReadBadgeText));
            }
        }
    }

    public bool IsRead => _source.IsRead;
    public string ReadBadgeText => _source.IsRead ? "Đã đọc" : "Chưa đọc";

    public string Category => _source.NotificationType switch
    {
        NotificationInboxTypes.Incident => "Sự cố",
        NotificationInboxTypes.Trip => "Chuyến xe",
        NotificationInboxTypes.Assignment => "Phân công",
        NotificationInboxTypes.Payment => "Thanh toán",
        NotificationInboxTypes.Schedule => "Lịch làm việc",
        NotificationInboxTypes.System => "Hệ thống",
        NotificationInboxTypes.Account => "Tài khoản",
        _ => "Thông báo"
    };

    public string CreatedDisplay =>
        _source.CreatedAt.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm:ss");

    public string ActionLabel => (_source.RelatedEntityType?.ToUpperInvariant(), _source.RelatedEntityId) switch
    {
        ("TRIP", > 0) => "Mở chuyến",
        ("TRANSPORT_REQUEST", > 0) => "Mở yêu cầu",
        ("QUOTATION", > 0) => "Mở báo giá",
        ("CONTRACT", > 0) => "Mở hợp đồng",
        ("WORK_SCHEDULE", > 0) => "Mở lịch làm việc",
        _ => string.Empty
    };

    public bool CanNavigate => ActionLabel.Length > 0;

    public void UpdateReadState(bool isRead, DateTimeOffset? readAt)
    {
        Source = _source with { IsRead = isRead, ReadAt = readAt };
    }
}

public sealed class NotificationViewModel(
    INotificationApiClient? api = null,
    INotificationInboxApiClient? inboxApi = null,
    AdminNotificationBadgeCoordinator? badge = null) : BaseViewModel
{
    public IReadOnlyList<NotificationFilter> Filters { get; } =
    [
        new(NotificationKinds.All, "Tất cả loại"),
        new(NotificationKinds.Assignment, "Phân công tài xế"),
        new(NotificationKinds.WaitingAssignment, "Chuyến chờ phân công"),
        new(NotificationKinds.OverdueDelivery, "Điểm giao quá hạn"),
        new(NotificationKinds.StaleGps, "GPS đã cũ"),
        new(NotificationKinds.MissingGps, "Chưa có GPS")
    ];

    public IReadOnlyList<NotificationFilter> InboxTypeFilters { get; } =
    [
        new(NotificationInboxTypes.All, "Tất cả loại"),
        new(NotificationInboxTypes.Incident, "Sự cố"),
        new(NotificationInboxTypes.Trip, "Chuyến xe"),
        new(NotificationInboxTypes.Assignment, "Phân công"),
        new(NotificationInboxTypes.Payment, "Thanh toán"),
        new(NotificationInboxTypes.Schedule, "Lịch làm việc"),
        new(NotificationInboxTypes.System, "Hệ thống"),
        new(NotificationInboxTypes.Account, "Tài khoản")
    ];

    public ObservableCollection<NotificationRow> Items { get; } = [];
    public ObservableCollection<NotificationInboxRow> InboxItems { get; } = [];

    // Live operational feed state
    private NotificationFeedQuery _query = new();
    private CancellationTokenSource? _read;
    private int _generation;
    private int _page = 1;
    private int _pages = 1;
    private bool _loading;
    private bool _hasSnapshot;
    private string _search = string.Empty;
    private string _kind = NotificationKinds.All;
    private string _status = "Chưa tải thông báo.";
    private string _summary = "Chưa có dữ liệu để hiển thị.";
    private string _empty = string.Empty;

    // Persisted inbox state
    private NotificationInboxQuery _inboxQuery = new();
    private CancellationTokenSource? _inboxRead;
    private int _inboxGeneration;
    private int _inboxPage = 1;
    private int _inboxPages = 1;
    private int _inboxUnreadCount;
    private long _outcomeEpoch;
    private bool _inboxLoading;
    private bool _inboxHasSnapshot;
    private bool _inboxMutating;
    private bool _inboxWriteLocked;
    private bool _inboxUnreadOnly;
    private string _inboxSearch = string.Empty;
    private string _inboxType = NotificationInboxTypes.All;
    private string _inboxStatus = "Chưa tải hộp thư hệ thống.";
    private string _inboxSummary = string.Empty;
    private string _inboxEmpty = string.Empty;
    private string _inboxOutcomeMessage = string.Empty;

    public string Search { get => _search; set => SetProperty(ref _search, value); }
    public string SelectedKind { get => _kind; set => SetProperty(ref _kind, value); }
    public bool IsLoading
    {
        get => _loading;
        private set
        {
            if (SetProperty(ref _loading, value))
            {
                ChangedButtons();
            }
        }
    }

    public bool CanReload => !IsLoading;
    public bool CanPrevious => !IsLoading && _page > 1;
    public bool CanNext => !IsLoading && _page < _pages;
    public bool HasSnapshot => _hasSnapshot;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public string EmptyMessage { get => _empty; private set => SetProperty(ref _empty, value); }

    public string InboxSearch { get => _inboxSearch; set => SetProperty(ref _inboxSearch, value); }
    public string SelectedInboxType { get => _inboxType; set => SetProperty(ref _inboxType, value); }
    public bool InboxUnreadOnly { get => _inboxUnreadOnly; set => SetProperty(ref _inboxUnreadOnly, value); }
    public bool HasInboxSnapshot => _inboxHasSnapshot;
    public bool HasInboxClient => inboxApi is not null;

    public int InboxUnreadCount
    {
        get => _inboxUnreadCount;
        private set
        {
            if (SetProperty(ref _inboxUnreadCount, value))
            {
                OnPropertyChanged(nameof(HasUnreadInbox));
                OnPropertyChanged(nameof(InboxUnreadBadgeText));
                ChangedInboxButtons();
            }
        }
    }

    public bool HasUnreadInbox => _inboxUnreadCount > 0;
    public string InboxUnreadBadgeText => $"{_inboxUnreadCount} chưa đọc";

    public bool InboxIsLoading
    {
        get => _inboxLoading;
        private set
        {
            if (SetProperty(ref _inboxLoading, value))
            {
                ChangedInboxButtons();
            }
        }
    }

    public bool IsInboxMutating
    {
        get => _inboxMutating;
        private set
        {
            if (SetProperty(ref _inboxMutating, value))
            {
                ChangedInboxButtons();
            }
        }
    }

    public bool InboxWriteLocked
    {
        get => _inboxWriteLocked;
        private set
        {
            if (SetProperty(ref _inboxWriteLocked, value))
            {
                ChangedInboxButtons();
            }
        }
    }

    public string InboxOutcomeMessage { get => _inboxOutcomeMessage; private set => SetProperty(ref _inboxOutcomeMessage, value); }
    public string InboxStatus { get => _inboxStatus; private set => SetProperty(ref _inboxStatus, value); }
    public string InboxSummary { get => _inboxSummary; private set => SetProperty(ref _inboxSummary, value); }
    public string InboxEmptyMessage { get => _inboxEmpty; private set => SetProperty(ref _inboxEmpty, value); }
    public bool CanInboxReload => !InboxIsLoading && !IsInboxMutating;
    public bool CanInboxPrevious => !InboxIsLoading && !IsInboxMutating && _inboxPage > 1;
    public bool CanInboxNext => !InboxIsLoading && !IsInboxMutating && _inboxPage < _inboxPages;
    public bool CanMarkAllInboxRead => !InboxIsLoading && !IsInboxMutating && !InboxWriteLocked && _inboxUnreadCount > 0;

    // Live feed methods (preserved 100%)
    public Task RefreshAsync(CancellationToken ct = default) => IsLoading ? Task.CompletedTask : LoadAsync(_query, ct);

    public Task RefreshCurrentAsync(CancellationToken ct = default)
    {
        var search = Search.Trim();
        var sameFilter = SelectedKind == _query.Kind && search == _query.Search;
        return LoadAsync(new()
        {
            Kind = SelectedKind,
            Search = search,
            Page = sameFilter ? _page : 1
        }, ct);
    }

    public Task ApplyFiltersAsync(CancellationToken ct = default) =>
        LoadAsync(new() { Kind = SelectedKind, Search = Search }, ct);

    public Task PreviousAsync(CancellationToken ct = default) =>
        CanPrevious ? LoadAsync(_query with { Page = _page - 1 }, ct) : Task.CompletedTask;

    public Task NextAsync(CancellationToken ct = default) =>
        CanNext ? LoadAsync(_query with { Page = _page + 1 }, ct) : Task.CompletedTask;

    // Persisted inbox methods
    public Task RefreshInboxAsync(CancellationToken ct = default) =>
        LoadInboxAsync(_inboxQuery, ct);

    public Task ApplyInboxFiltersAsync(CancellationToken ct = default) =>
        LoadInboxAsync(new NotificationInboxQuery
        {
            Type = SelectedInboxType,
            UnreadOnly = InboxUnreadOnly,
            Search = InboxSearch.Trim(),
            Page = 1,
            PageSize = _inboxQuery.PageSize
        }, ct);

    public Task PreviousInboxAsync(CancellationToken ct = default) =>
        CanInboxPrevious ? LoadInboxAsync(_inboxQuery with { Page = _inboxPage - 1 }, ct) : Task.CompletedTask;

    public Task NextInboxAsync(CancellationToken ct = default) =>
        CanInboxNext ? LoadInboxAsync(_inboxQuery with { Page = _inboxPage + 1 }, ct) : Task.CompletedTask;

    public async Task MarkInboxReadAsync(long notificationId, CancellationToken ct = default)
    {
        if (inboxApi is null || IsInboxMutating || InboxWriteLocked || notificationId <= 0)
        {
            return;
        }

        // Invalidate any in-flight inbox GET so a pre-mutation read can never overwrite or unlock later OutcomeUnknown.
        CancelInboxRead();
        var mutationGeneration = _inboxGeneration;
        var shouldReloadFiltered = false;
        IsInboxMutating = true;
        InboxStatus = "Đang đánh dấu đã đọc…";

        try
        {
            var result = await inboxApi.MarkReadAsync(notificationId, ct);
            var existing = InboxItems.FirstOrDefault(r => r.Source.Id == notificationId);
            existing?.UpdateReadState(result.IsRead, result.ReadAt);
            InboxUnreadCount = result.UnreadCount;
            badge?.NotifyMutationCompleted(result.UnreadCount);
            InboxStatus = "Đã đánh dấu đã đọc.";
            shouldReloadFiltered = _inboxQuery.UnreadOnly;
        }
        catch (Exception error)
        {
            HandleInboxMutationError(error);
        }
        finally
        {
            IsInboxMutating = false;
        }

        if (shouldReloadFiltered && !ct.IsCancellationRequested && _inboxGeneration == mutationGeneration)
        {
            await LoadInboxAsync(_inboxQuery, ct);
        }
    }

    public async Task MarkAllInboxReadAsync(CancellationToken ct = default)
    {
        if (inboxApi is null || IsInboxMutating || InboxWriteLocked)
        {
            return;
        }

        CancelInboxRead();
        var mutationGeneration = _inboxGeneration;
        var shouldReloadFiltered = false;
        IsInboxMutating = true;
        InboxStatus = "Đang đánh dấu đọc tất cả…";

        try
        {
            var result = await inboxApi.MarkAllReadAsync(ct);
            var now = DateTimeOffset.UtcNow;
            foreach (var row in InboxItems.Where(r => !r.IsRead))
            {
                row.UpdateReadState(true, row.Source.CreatedAt > now ? row.Source.CreatedAt : now);
            }

            InboxUnreadCount = result.UnreadCount;
            badge?.NotifyMutationCompleted(result.UnreadCount);
            InboxStatus = result.UnreadCount == 0
                ? $"Đã đánh dấu đã đọc {result.MarkedCount} thông báo."
                : $"Đã đánh dấu {result.MarkedCount} thông báo; vẫn còn {result.UnreadCount} thông báo mới chưa đọc.";
            shouldReloadFiltered = _inboxQuery.UnreadOnly;
        }
        catch (Exception error)
        {
            HandleInboxMutationError(error);
        }
        finally
        {
            IsInboxMutating = false;
        }

        if (shouldReloadFiltered && !ct.IsCancellationRequested && _inboxGeneration == mutationGeneration)
        {
            await LoadInboxAsync(_inboxQuery, ct);
        }
    }

    public void Deactivate()
    {
        // Cancel both read streams while preserving InboxWriteLocked / _outcomeEpoch across navigation.
        _generation++;
        _read?.Cancel();
        _read = null;
        IsLoading = false;

        CancelInboxRead();
        InboxIsLoading = false;
    }

    private void CancelInboxRead()
    {
        _inboxGeneration++;
        _inboxRead?.Cancel();
        _inboxRead = null;
        InboxIsLoading = false;
    }

    private void HandleInboxMutationError(Exception error)
    {
        if (IsAmbiguousWriteError(error))
        {
            _outcomeEpoch++;
            InboxWriteLocked = true;
            InboxOutcomeMessage = "Chưa xác định được kết quả cập nhật. Vui lòng bấm \"Tải lại hộp thư\" để kiểm tra trạng thái mới nhất trước khi thao tác tiếp.";
            InboxStatus = InboxOutcomeMessage;
            return;
        }

        InboxStatus = error is AuthenticationApiException apiEx
            ? apiEx.Message
            : "Không thể cập nhật trạng thái thông báo. Vui lòng thử lại.";
    }

    private static bool IsAmbiguousWriteError(Exception error)
    {
        if (error is not AuthenticationApiException apiEx)
        {
            return true;
        }

        if (apiEx.IsTimeout || apiEx.StatusCode is null)
        {
            return true;
        }

        return (int)apiEx.StatusCode >= 500;
    }

    private async Task LoadAsync(NotificationFeedQuery query, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return;
        }

        _read?.Cancel();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _read = read;
        var generation = ++_generation;
        IsLoading = true;
        Status = _hasSnapshot
            ? "Đang làm mới; đang hiển thị kết quả lần tải trước."
            : "Đang tải thông báo…";
        try
        {
            if (api == null)
            {
                throw new AuthenticationApiException("Chưa thiết lập dịch vụ Thông báo.");
            }

            var response = await api.ReadAsync(query, read.Token);
            read.Token.ThrowIfCancellationRequested();
            if (generation != _generation)
            {
                return;
            }

            Items.Clear();
            foreach (var item in response.Items)
            {
                Items.Add(new(item));
            }

            _page = response.Page;
            _pages = Math.Max(1, (response.Total + response.PageSize - 1) / response.PageSize);
            _query = query with
            {
                Page = response.Page,
                PageSize = response.PageSize,
                Kind = response.Kind,
                Search = response.Search
            };
            _hasSnapshot = true;
            OnPropertyChanged(nameof(HasSnapshot));

            var name = Filters.FirstOrDefault(f => f.Code == response.Kind)?.Name ?? response.Kind;
            Summary = $"Trang {_page}/{_pages} · {response.Total} kết quả · {name}"
                + (response.Search.Length == 0 ? "" : $" · Từ khóa: {response.Search}");
            EmptyMessage = response.Total == 0
                ? "Không có cảnh báo hoặc phân công phù hợp với bộ lọc."
                : "";
            Status = $"Cập nhật {response.GeneratedAt.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm:ss} (UTC+7)";
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (generation != _generation)
            {
                return;
            }

            Status = (error is AuthenticationApiException ? error.Message : "Không tải được Thông báo. Vui lòng thử lại.")
                + (_hasSnapshot ? " Đang hiển thị dữ liệu cũ và bộ lọc của lần tải trước." : " Chưa có dữ liệu để hiển thị.");
        }
        finally
        {
            if (ReferenceEquals(_read, read))
            {
                _read = null;
            }

            if (generation == _generation)
            {
                IsLoading = false;
                ChangedButtons();
            }
        }
    }

    private async Task LoadInboxAsync(NotificationInboxQuery query, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || IsInboxMutating)
        {
            return;
        }

        _inboxRead?.Cancel();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _inboxRead = read;
        var generation = ++_inboxGeneration;
        var startOutcomeEpoch = _outcomeEpoch;
        InboxIsLoading = true;
        InboxStatus = _inboxHasSnapshot
            ? "Đang tải lại hộp thư…"
            : "Đang tải hộp thư hệ thống…";

        try
        {
            if (inboxApi is null)
            {
                throw new AuthenticationApiException("Chưa thiết lập dịch vụ hộp thư thông báo.");
            }

            var response = await inboxApi.ReadInboxAsync(query, read.Token);
            read.Token.ThrowIfCancellationRequested();
            if (generation != _inboxGeneration)
            {
                return;
            }

            InboxItems.Clear();
            foreach (var item in response.Items)
            {
                InboxItems.Add(new(item));
            }

            _inboxPage = response.Page;
            _inboxPages = Math.Max(1, (response.Total + response.PageSize - 1) / response.PageSize);
            _inboxQuery = query with
            {
                Page = response.Page,
                PageSize = response.PageSize,
                Type = response.Type,
                UnreadOnly = response.UnreadOnly,
                Search = response.Search
            };
            _inboxHasSnapshot = true;
            OnPropertyChanged(nameof(HasInboxSnapshot));

            InboxUnreadCount = response.UnreadCount;
            badge?.NotifyMutationCompleted(response.UnreadCount);

            // Only a recovery GET initiated strictly AFTER entering OutcomeUnknown may clear the write lock.
            if (InboxWriteLocked && startOutcomeEpoch == _outcomeEpoch)
            {
                InboxWriteLocked = false;
                InboxOutcomeMessage = string.Empty;
            }

            var typeLabel = InboxTypeFilters.FirstOrDefault(f => f.Code == response.Type)?.Name ?? response.Type;
            InboxSummary = $"Trang {_inboxPage}/{_inboxPages} · {response.Total} thông báo · {typeLabel}"
                + (response.UnreadOnly ? " · Chỉ chưa đọc" : "")
                + (response.Search.Length == 0 ? "" : $" · Từ khóa: {response.Search}");
            InboxEmptyMessage = response.Total == 0
                ? "Chưa có thông báo nào phù hợp với bộ lọc."
                : string.Empty;
            InboxStatus = $"Cập nhật {response.GeneratedAt.ToOffset(TimeSpan.FromHours(7)):HH:mm:ss dd/MM/yyyy}";
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (generation != _inboxGeneration)
            {
                return;
            }

            InboxStatus = (error is AuthenticationApiException ? error.Message : "Không tải được hộp thư thông báo. Vui lòng thử lại.")
                + (_inboxHasSnapshot ? " Đang giữ kết quả lần tải trước." : "");
        }
        finally
        {
            if (ReferenceEquals(_inboxRead, read))
            {
                _inboxRead = null;
            }

            if (generation == _inboxGeneration)
            {
                InboxIsLoading = false;
                ChangedInboxButtons();
            }
        }
    }

    private void ChangedButtons()
    {
        OnPropertyChanged(nameof(CanReload));
        OnPropertyChanged(nameof(CanPrevious));
        OnPropertyChanged(nameof(CanNext));
    }

    private void ChangedInboxButtons()
    {
        OnPropertyChanged(nameof(CanInboxReload));
        OnPropertyChanged(nameof(CanInboxPrevious));
        OnPropertyChanged(nameof(CanInboxNext));
        OnPropertyChanged(nameof(CanMarkAllInboxRead));
    }
}
