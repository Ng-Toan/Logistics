using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class TransportRequestListViewModel : BaseViewModel
{
    private readonly ITransportRequestApiClient _apiClient;

    private bool _isBusy;
    private string _statusMessage = string.Empty;
    private string _searchText = string.Empty;
    private RequestStatusOption? _selectedStatus;
    private TransportRequestListItem? _selectedRequest;
    private int _page = 1;
    private int _requestedPage = 1;
    private bool _filtersPending;
    private long _filterRevision;
    private long _totalCount;
    public string PageText => $"Trang {_page} · Tổng {_totalCount} yêu cầu";
    public bool CanFilter => !IsBusy;
    public AsyncRelayCommand PreviousPageCommand { get; }
    public AsyncRelayCommand NextPageCommand { get; }

    public TransportRequestListViewModel(
        ITransportRequestApiClient apiClient)
    {
        _apiClient = apiClient;

        RequestsView = CollectionViewSource.GetDefaultView(RequestItems);
        PreviousPageCommand = new AsyncRelayCommand(async () => { _requestedPage = _page - 1; await LoadAsync(); }, () => !IsBusy && !_filtersPending && _page > 1);
        NextPageCommand = new AsyncRelayCommand(async () => { _requestedPage = _page + 1; await LoadAsync(); }, () => !IsBusy && !_filtersPending && (long)_page * 25 < _totalCount);

        RefreshCommand = new AsyncRelayCommand(
            () => LoadAsync(),
            () => !IsBusy);

        SelectedStatus = StatusOptions[0];
    }

    public ObservableCollection<TransportRequestListItem> RequestItems
    {
        get;
    } = [];

    public ICollectionView RequestsView { get; }

    public AsyncRelayCommand RefreshCommand { get; }

    public IReadOnlyList<RequestStatusOption> StatusOptions { get; } =
    [
        new(null, "Tất cả trạng thái"),
        new("Draft", "Bản nháp"),
        new("PendingReview", "Chờ duyệt"),
        new("Approved", "Đã duyệt"),
        new("Rejected", "Đã từ chối"),
        new("ReadyForDispatch", "Sẵn sàng điều phối"),
        new("InProgress", "Đang thực hiện"),
        new("Completed", "Đã hoàn thành"),
        new("Closed", "Đã đóng"),
        new("Cancelled", "Đã hủy")
    ];

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                PreviousPageCommand.NotifyCanExecuteChanged();
                NextPageCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(RefreshButtonText));
                OnPropertyChanged(nameof(CanFilter));
            }
        }
    }

    public string RefreshButtonText =>
        IsBusy ? "Đang tải..." : "Làm mới";

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                _filtersPending = true;
                _filterRevision++;
                PreviousPageCommand.NotifyCanExecuteChanged(); NextPageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public RequestStatusOption? SelectedStatus
    {
        get => _selectedStatus;
        set
        {
            if (SetProperty(ref _selectedStatus, value))
            {
                _filtersPending = true;
                _filterRevision++;
                PreviousPageCommand.NotifyCanExecuteChanged(); NextPageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public TransportRequestListItem? SelectedRequest
    {
        get => _selectedRequest;
        set => SetProperty(ref _selectedRequest, value);
    }

    public async Task LoadAsync(
        CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Đang tải yêu cầu vận chuyển...";

        var selectedId = SelectedRequest?.Id;
        var filterRevision = _filterRevision;

        try
        {
            var page = await _apiClient.GetPageAsync(new TransportRequestListQuery
                { Page = _filtersPending ? 1 : _requestedPage, PageSize = 25, Search = SearchText, Status = SelectedStatus?.Code },
                cancellationToken);
            var requests = page.Items;
            cancellationToken.ThrowIfCancellationRequested();
            if (filterRevision != _filterRevision)
            {
                StatusMessage = "Tiêu chí đã thay đổi. Bấm Làm mới để áp dụng; đang giữ kết quả cũ.";
                return;
            }
            _totalCount = page.TotalCount;
            _page = page.Page;
            _filtersPending = false;
            OnPropertyChanged(nameof(PageText));

            RequestItems.Clear();

            foreach (var request in requests)
            {
                RequestItems.Add(new TransportRequestListItem(request));
            }

            RequestsView.Refresh();

            SelectedRequest = selectedId.HasValue
                ? RequestItems.FirstOrDefault(
                    item => item.Id == selectedId.Value)
                : null;

            StatusMessage = RequestItems.Count == 0
                ? "Chưa có yêu cầu vận chuyển."
                : $"Đã tải {RequestItems.Count} yêu cầu vận chuyển.";
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            StatusMessage = "Đã hủy tải danh sách.";
        }
        catch (AuthenticationApiException exception)
        {
            // Không xóa danh sách cũ khi API lỗi.
            StatusMessage = "Không tải được danh sách. "
                + exception.Message;
        }
        catch (Exception)
        {
            StatusMessage =
                "Không tải được danh sách. Vui lòng thử lại.";
        }
        finally
        {
            _requestedPage = _page;
            IsBusy = false;
        }
    }

    private bool FilterRequest(object value)
    {
        if (value is not TransportRequestListItem item)
        {
            return false;
        }

        var keyword = SearchText?.Trim() ?? string.Empty;

        var matchesKeyword =
            keyword.Length == 0
            || item.RequestCode.Contains(
                keyword, StringComparison.OrdinalIgnoreCase)
            || item.CustomerName.Contains(
                keyword, StringComparison.OrdinalIgnoreCase);

        var statusCode = SelectedStatus?.Code;

        var matchesStatus =
            string.IsNullOrEmpty(statusCode)
            || item.Status == statusCode;

        return matchesKeyword && matchesStatus;
    }
}

public sealed record RequestStatusOption(
    string? Code,
    string Label);

public sealed class TransportRequestListItem(
    TransportRequestSummaryResponse response)
{
    public long Id => response.Id;

    public string RequestCode => response.RequestCode;

    public string CustomerName => response.CustomerName;

    public string Status => response.Status;

    public bool CanEditDraft =>
    response.Status == "Draft"
    && response.SourceType == "Manual"
    && response.RequestType == "Normal";

    public decimal TotalWeightKg => response.TotalWeightKg;

    public decimal TotalVolumeM3 => response.TotalVolumeM3;

    public int PickupCount => response.PickupCount;

    public int DeliveryCount => response.DeliveryCount;

    public int CargoLotCount => response.CargoLotCount;

    public long RowVersion => response.RowVersion;

    public string StatusText => Status switch
    {
        "Draft" => "Bản nháp",
        "PendingReview" => "Chờ duyệt",
        "Approved" => "Đã duyệt",
        "Rejected" => "Đã từ chối",
        "ReadyForDispatch" => "Sẵn sàng điều phối",
        "InProgress" => "Đang thực hiện",
        "Completed" => "Đã hoàn thành",
        "Closed" => "Đã đóng",
        "Cancelled" => "Đã hủy",
        _ => "Trạng thái chưa được hỗ trợ"
    };
}
