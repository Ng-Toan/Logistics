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
        NotificationKinds.Assignment => "Phân công", NotificationKinds.WaitingAssignment => "Chờ phân công",
        NotificationKinds.OverdueDelivery => "Quá hạn giao", NotificationKinds.StaleGps => "GPS đã cũ",
        NotificationKinds.MissingGps => "Chưa có GPS", _ => "Thông báo"
    };
    public string TimeDisplay => (Source.Kind switch
    {
        NotificationKinds.Assignment => "Phân công lúc", NotificationKinds.WaitingAssignment => "Dự kiến bắt đầu",
        NotificationKinds.OverdueDelivery => "Hạn giao", NotificationKinds.StaleGps => "Vị trí cuối",
        NotificationKinds.MissingGps => "Bắt đầu công việc", _ => "Mốc dữ liệu"
    }) + $": {Source.BasisAt.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm:ss} (UTC+7)";
    public string GpsSource => Source.Kind != NotificationKinds.StaleGps ? "" : Source.IsSimulated ? "GPS mô phỏng" : "GPS thiết bị";
}

public sealed class NotificationViewModel(INotificationApiClient? api = null) : BaseViewModel
{
    public IReadOnlyList<NotificationFilter> Filters { get; } =
    [new(NotificationKinds.All, "Tất cả loại"), new(NotificationKinds.Assignment, "Phân công tài xế"),
        new(NotificationKinds.WaitingAssignment, "Chuyến chờ phân công"), new(NotificationKinds.OverdueDelivery, "Điểm giao quá hạn"),
        new(NotificationKinds.StaleGps, "GPS đã cũ"), new(NotificationKinds.MissingGps, "Chưa có GPS")];
    public ObservableCollection<NotificationRow> Items { get; } = [];
    private NotificationFeedQuery _query = new();
    private CancellationTokenSource? _read;
    private int _generation, _page = 1, _pages = 1;
    private bool _loading, _hasSnapshot;
    private string _search = "", _kind = NotificationKinds.All, _status = "Chưa tải thông báo.",
        _summary = "Chưa có dữ liệu để hiển thị.", _empty = "";
    public string Search { get => _search; set => SetProperty(ref _search, value); }
    public string SelectedKind { get => _kind; set => SetProperty(ref _kind, value); }
    public bool IsLoading { get => _loading; private set { if (SetProperty(ref _loading, value)) ChangedButtons(); } }
    public bool CanReload => !IsLoading;
    public bool CanPrevious => !IsLoading && _page > 1;
    public bool CanNext => !IsLoading && _page < _pages;
    public bool HasSnapshot => _hasSnapshot;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public string EmptyMessage { get => _empty; private set => SetProperty(ref _empty, value); }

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
    public Task ApplyFiltersAsync(CancellationToken ct = default) => LoadAsync(new() { Kind = SelectedKind, Search = Search }, ct);
    public Task PreviousAsync(CancellationToken ct = default) => CanPrevious ? LoadAsync(_query with { Page = _page - 1 }, ct) : Task.CompletedTask;
    public Task NextAsync(CancellationToken ct = default) => CanNext ? LoadAsync(_query with { Page = _page + 1 }, ct) : Task.CompletedTask;
    public void Deactivate()
    {
        _generation++; _read?.Cancel(); _read = null; IsLoading = false;
    }
    private async Task LoadAsync(NotificationFeedQuery query, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        _read?.Cancel();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _read = read;
        var generation = ++_generation;
        IsLoading = true;
        Status = _hasSnapshot ? "Đang làm mới; đang hiển thị kết quả lần tải trước." : "Đang tải thông báo…";
        try
        {
            if (api == null) throw new AuthenticationApiException("Chưa thiết lập dịch vụ Thông báo.");
            var response = await api.ReadAsync(query, read.Token);
            read.Token.ThrowIfCancellationRequested();
            if (generation != _generation) return;
            Items.Clear(); foreach (var item in response.Items) Items.Add(new(item));
            _page = response.Page; _pages = Math.Max(1, (response.Total + response.PageSize - 1) / response.PageSize);
            _query = query with { Page = response.Page, PageSize = response.PageSize, Kind = response.Kind, Search = response.Search };
            _hasSnapshot = true; OnPropertyChanged(nameof(HasSnapshot));
            var name = Filters.FirstOrDefault(f => f.Code == response.Kind)?.Name ?? response.Kind;
            Summary = $"Trang {_page}/{_pages} · {response.Total} kết quả · {name}" +
                (response.Search.Length == 0 ? "" : $" · Từ khóa: {response.Search}");
            EmptyMessage = response.Total == 0 ? "Không có cảnh báo hoặc phân công phù hợp với bộ lọc." : "";
            Status = $"Cập nhật {response.GeneratedAt.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm:ss} (UTC+7)";
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (generation != _generation) return;
            Status = (error is AuthenticationApiException ? error.Message : "Không tải được Thông báo. Vui lòng thử lại.") +
                (_hasSnapshot ? " Đang hiển thị dữ liệu cũ và bộ lọc của lần tải trước." : " Chưa có dữ liệu để hiển thị.");
        }
        finally
        {
            if (ReferenceEquals(_read, read)) _read = null;
            if (generation == _generation) { IsLoading = false; ChangedButtons(); }
        }
    }
    private void ChangedButtons()
    { OnPropertyChanged(nameof(CanReload)); OnPropertyChanged(nameof(CanPrevious)); OnPropertyChanged(nameof(CanNext)); }
}
