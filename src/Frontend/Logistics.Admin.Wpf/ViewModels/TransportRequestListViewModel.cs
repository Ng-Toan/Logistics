using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestListViewModel : BaseViewModel
{
    private readonly ITransportRequestApiClient _apiClient;
    public bool IsStaff { get; }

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
    private bool _hasLoaded;
    public string PageText => $"Trang {_page} · Tổng {_totalCount} yêu cầu";
    public AsyncRelayCommand PreviousPageCommand { get; }
    public AsyncRelayCommand NextPageCommand { get; }

    public TransportRequestListViewModel(
        ITransportRequestApiClient apiClient, RequestReviewCoordinator? review = null, IAuthenticationSession? session = null)
    {
        _apiClient = apiClient;
        IsStaff = WorkspaceAccess.IsStaff(session);
        ExcelImport = new RequestExcelImportSession(apiClient);
        Review = review;

        RequestsView = CollectionViewSource.GetDefaultView(RequestItems);
        PreviousPageCommand = new AsyncRelayCommand(async () => { _requestedPage = _page - 1; await LoadAsync(); }, () => !IsBusy && !_filtersPending && _page > 1);
        NextPageCommand = new AsyncRelayCommand(async () => { _requestedPage = _page + 1; await LoadAsync(); }, () => !IsBusy && !_filtersPending && (long)_page * 25 < _totalCount);

        RefreshCommand = new AsyncRelayCommand(
            () => LoadAsync(),
            () => !IsBusy);
        SearchCommand = new AsyncRelayCommand(() => SearchAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(SearchText));

        _selectedStatus = StatusOptions[0];
    }

    public ObservableCollection<TransportRequestListItem> RequestItems
    {
        get;
    } = [];

    public ICollectionView RequestsView { get; }

    public event Action? DataLoaded;
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SearchCommand { get; }
    public bool ShowEmptyState => _hasLoaded && !IsBusy && _dataCurrent && !_filtersPending && RequestItems.Count == 0;
    public string EmptyStateText => string.IsNullOrWhiteSpace(SearchText) && string.IsNullOrEmpty(SelectedStatus?.Code)
        ? "Chưa có yêu cầu vận chuyển."
        : "Không có yêu cầu phù hợp với từ khóa và trạng thái đã chọn.";
    public RequestExcelImportSession ExcelImport { get; }

    public IReadOnlyList<RequestStatusOption> StatusOptions { get; } =
    [
        new(null, "Tất cả trạng thái"),
        new("Draft", "Bản nháp"),
        new("PendingReview", "Chờ duyệt"),
        new("Approved", "Đã duyệt"),
        new("Rejected", "Đã từ chối"),
        new("ReadyForDispatch", "Sẵn sàng điều phối"),
        new("Dispatched", "Đã điều phối"),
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
                SearchCommand.NotifyCanExecuteChanged();
                PreviousPageCommand.NotifyCanExecuteChanged();
                NextPageCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(RefreshButtonText));
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(EmptyStateText));
                NotifyReviewState();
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
                OnPropertyChanged(nameof(ShowEmptyState));
                SearchCommand.NotifyCanExecuteChanged();
                if (!IsBusy) StatusMessage = string.IsNullOrWhiteSpace(value)
                    ? "Bấm Làm mới để áp dụng danh sách không có từ khóa."
                    : "Bấm Tìm hoặc nhấn Enter để áp dụng từ khóa.";
                NotifyReviewState();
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
                OnPropertyChanged(nameof(ShowEmptyState));
                NotifyReviewState();
                PreviousPageCommand.NotifyCanExecuteChanged(); NextPageCommand.NotifyCanExecuteChanged();
                _requestedPage = 1;
                // Status selection applies immediately; reads can supersede an older in-flight page.
                _ = LoadAsync();
            }
        }
    }

    public TransportRequestListItem? SelectedRequest
    {
        get => _selectedRequest;
        set { if(SetProperty(ref _selectedRequest, value))NotifyReviewState(); }
    }

    public Task SearchAsync(CancellationToken cancellationToken = default)
    {
        _requestedPage = 1;
        return LoadAsync(cancellationToken);
    }

    public async Task LoadAsync(
        CancellationToken cancellationToken = default)
    {
        var loadRevision = ++_loadRevision;

        IsBusy = true;
        StatusMessage = "Đang tải yêu cầu vận chuyển...";

        var selectedId = SelectedRequest?.Id;
        var filterRevision = _filterRevision;
        var reviewRevision=Review?.Revision;
        var query = new TransportRequestListQuery
            { Page = _filtersPending ? 1 : _requestedPage, PageSize = 25, Search = SearchText, Status = SelectedStatus?.Code,Scope="Roots" };

        try
        {
            var page = await _apiClient.GetPageAsync(query, cancellationToken);
            if(loadRevision!=_loadRevision)return;
            if(filterRevision!=_filterRevision)
            {
                StatusMessage = "Tiêu chí đã thay đổi. Bấm Tìm hoặc nhấn Enter để áp dụng; đang giữ kết quả cũ.";
                return;
            }
            if(page.Items.Count==0&&page.Page>1)
                page=await _apiClient.GetPageAsync(new(){Page=(int)Math.Max(1,(page.TotalCount+24)/25),PageSize=25,Search=query.Search,Status=query.Status,CustomerId=query.CustomerId,Scope=query.Scope},cancellationToken);
            var requests = page.Items;
            cancellationToken.ThrowIfCancellationRequested();
            if(loadRevision!=_loadRevision)return;
            if (filterRevision != _filterRevision)
            {
                StatusMessage = "Tiêu chí đã thay đổi. Bấm Tìm hoặc nhấn Enter để áp dụng; đang giữ kết quả cũ.";
                return;
            }
            _totalCount = page.TotalCount;
            _page = page.Page;
            _dataCurrent=true;
            _hasLoaded = true;
            _filtersPending = false;
            OnPropertyChanged(nameof(PageText));

            RequestItems.Clear();

            foreach (var request in requests)
            {
                RequestItems.Add(new TransportRequestListItem(request));
                Review?.ReadSucceeded(request.Id,reviewRevision);
            }

            RequestsView.Refresh();

            SelectedRequest = selectedId.HasValue
                ? RequestItems.FirstOrDefault(
                    item => item.Id == selectedId.Value)
                : null;

            StatusMessage = RequestItems.Count == 0
                ? EmptyStateText
                : $"Đã tải {RequestItems.Count} yêu cầu vận chuyển.";
            DataLoaded?.Invoke();
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            if(loadRevision!=_loadRevision)return;
            StatusMessage = "Đã hủy tải danh sách.";
        }
        catch (AuthenticationApiException exception)
        {
            if(loadRevision!=_loadRevision)return;
            _dataCurrent=false;
            // Không xóa danh sách cũ khi API lỗi.
            StatusMessage = "Không tải được danh sách. "
                + exception.Message + (_filtersPending ? " Đang giữ kết quả cũ; bộ lọc mới chưa được áp dụng. Bấm Làm mới để thử lại." : "");
        }
        catch (Exception)
        {
            if(loadRevision!=_loadRevision)return;
            _dataCurrent=false;
            StatusMessage =
                "Không tải được danh sách. Vui lòng thử lại." + (_filtersPending ? " Đang giữ kết quả cũ; bộ lọc mới chưa được áp dụng." : "");
        }
        finally
        {
            if(loadRevision==_loadRevision){_requestedPage = _page;IsBusy = false;NotifyReviewState();}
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
    public string RequestType => response.RequestType;
    public string RequestKind=>RequestType=="Redelivery"?"Hồ sơ giao bổ sung":"Yêu cầu gốc";
    public string FulfillmentText=>FulfillmentPresentation.Label(response.Fulfillment);
    public long Id => response.Id;

    public string RequestCode => response.RequestCode;

    public string CustomerName => response.CustomerName;

    public string Status => response.Status;

    public bool CanEditDraft =>
        response.Status == "Draft"
        && response.SourceType is "Manual" or "Excel" or "FixedForm"
        && response.RequestType == "Normal";

    public long? FrameworkAgreementId => response.FrameworkAgreementId;
    public string? FrameworkAgreementNumber => response.FrameworkAgreementNumber;
    public decimal? AgreedTotalAmount => response.AgreedTotalAmount;
    public bool IsFastTrack => response.IsFastTrack;
    public string FastTrackBadgeText => response.IsFastTrack
        ? (string.IsNullOrWhiteSpace(response.FrameworkAgreementNumber) ? "HĐNT" : $"HĐNT · {response.FrameworkAgreementNumber}")
        : "Thường";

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
        "Dispatched" => "Đã điều phối",
        "InProgress" => "Đang thực hiện",
        "Completed" => "Đã hoàn thành",
        "Closed" => "Đã đóng",
        "Cancelled" => "Đã hủy",
        _ => "Trạng thái chưa được hỗ trợ"
    };
}
