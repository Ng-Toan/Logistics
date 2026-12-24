using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.Staff;
namespace Logistics.Admin.Wpf.ViewModels;
public sealed class QuotationListViewModel : BaseViewModel
{
    private readonly IQuotationApiClient _api;
    private string _search = "", _status = "", _message = "Chưa tải báo giá.";
    private int _page = 1;
    private long _total;
    private bool _busy;
    private bool _listLoading, _listFailed, _loaded;
    private bool _pendingFilter;
    private long _listReadRevision;
    private QuotationSummaryResponse? _selected;
    private QuotationDetailResponse? _detail;
    private QuotationDeliveryResponse? _delivery;
    private string? _dispatchKey, _dispatchContext;
    private readonly IAuthenticationSession? _session;
    public QuotationListViewModel(IQuotationApiClient api, IAuthenticationSession? session = null)
    {
        _api = api;
        _session = session;
        RefreshCommand = new(async () => await LoadAsync(1), () => !IsBusy);
        SearchCommand = new(() => LoadAsync(1), () => !IsBusy && !string.IsNullOrWhiteSpace(Search));
        PreviousCommand = new(async () => await LoadAsync(_page - 1), () => !IsBusy && _page > 1);
        NextCommand = new(async () => await LoadAsync(_page + 1), () => !IsBusy && (long)_page * 25 < _total);
        DetailCommand = new(LoadDetailAsync, () => !IsBusy && Selected is not null);
        SendCommand = new(() => DispatchAsync(false), () => CanPublish);
        DeliveryCommand = new(LoadDeliveryAsync, () => !IsBusy && !IsStaff && Detail is not null);
        StatusOptions = Statuses.Select(status => new RequestStatusOption(status, Views.Quotes.QuoteStatusConverter.Label(status)))
            .Concat(IsStaff ? StaffReviewFilters.Options : []).ToArray();
    }
    public ObservableCollection<QuotationSummaryResponse> Items { get; } = [];
    public string[] Statuses { get; } = ["", "Draft", "Sent", "Accepted", "Rejected", "RevisionRequested", "Superseded"];
    public IReadOnlyList<RequestStatusOption> StatusOptions { get; }
    public bool CanOpenDetail => !IsBusy && Selected is not null;

    public string Search { get => _search; set { if (SetProperty(ref _search, value)) SearchCommand.NotifyCanExecuteChanged(); } }
    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public string PageLabel => _listLoading ? "Đang tải danh sách…" : _listFailed ? "Chưa tải được danh sách"
        : !_loaded ? "Chưa tải danh sách" : $"Trang {_page} · {_total} báo giá";
    public bool ListLoading => _listLoading;
    public bool ListFailed => _listFailed;
    public bool HasItems => _loaded && !_listLoading && !_listFailed && Items.Count > 0;
    public bool ShowListState => !HasItems;
    public string ListStateTitle => _listLoading ? "Đang tải báo giá" : _listFailed ? "Không tải được báo giá"
        : !_loaded ? "Danh sách báo giá" : "Chưa có báo giá phù hợp";
    public string ListStateHint => _listFailed ? Message : _listLoading ? "Vui lòng chờ trong giây lát."
        : "Tạo báo giá mới hoặc điều chỉnh bộ lọc tìm kiếm.";
    public bool HasDetail => Detail is not null;
    public bool IsStaff => WorkspaceAccess.IsStaff(_session);
    public System.Windows.Visibility AdminVisibility => IsStaff ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    public bool IsReviewEnabled => _session?.StaffWorkflowEnabled == true;
    public System.Windows.Visibility ReviewVisibility => Detail is not null && IsReviewEnabled
        ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public bool CanEditDetail => !IsBusy && Detail?.Quotation.Status == "Draft" && WorkspaceAccess.CanEdit(_session, Detail.Quotation.InternalReview);
    public bool CanPublish => CanEditDetail && WorkspaceAccess.CanPublish(_session, Detail?.Quotation.InternalReview);
    public bool CanSubmitReview => _session?.StaffWorkflowEnabled == true && CanEditDetail
        && Detail?.Quotation.InternalReview?.Status == "NOT_SUBMITTED";
    public string SubmitReviewLabel => Detail?.Quotation.InternalReview?.Status == "RETURNED" ? "Gửi duyệt lại" : "Gửi duyệt";
    public string ResubmissionNotice => Detail?.Quotation.InternalReview?.Status == "RETURNED"
        ? "Báo giá đã được trả lại. Hãy chỉnh sửa và lưu thay đổi trước khi gửi duyệt lại." : "";
    public bool CanDecideReview => !IsBusy && !IsStaff && _session?.StaffWorkflowEnabled == true
        && Detail?.Quotation is { Status: "Draft", InternalReview.Status: "PENDING_REVIEW" };
    public string ReviewStatus => WorkspaceAccess.ReviewLabel(Detail?.Quotation.InternalReview);
    public string? ReturnedReason => Detail?.Quotation.InternalReview?.ReturnReason;
    private string _reviewReason = "";
    private bool _returnReviewOpen, _validateReviewReason;
    public string ReviewReason
    {
        get => _reviewReason;
        set
        {
            if (!SetProperty(ref _reviewReason, value ?? "")) return;
            _validateReviewReason = true;
            NotifyReturnReview();
        }
    }
    public bool IsReturnReviewOpen => _returnReviewOpen;
    public bool CanConfirmReturnReview => IsReturnReviewOpen && CanDecideReview
        && QuotationReviewValidation.ReasonError(ReviewReason) is null;
    public string ReviewReasonError => _validateReviewReason ? QuotationReviewValidation.ReasonError(ReviewReason) ?? "" : "";
    public System.Windows.Visibility ReviewDecisionVisibility => !IsStaff && !IsReturnReviewOpen
        ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public bool BeginReturnReview()
    {
        if (!CanDecideReview) return false;
        _returnReviewOpen = true;
        NotifyReturnReview();
        return true;
    }
    public void CancelReturnReview()
    {
        if (!IsBusy) ResetReturnReview();
    }
    private void ResetReturnReview()
    {
        _returnReviewOpen = false;
        ReviewReason = "";
        _validateReviewReason = false;
        NotifyReturnReview();
    }
    private void NotifyReturnReview()
    {
        foreach (var name in new[] { nameof(IsReturnReviewOpen), nameof(CanConfirmReturnReview),
            nameof(ReviewReasonError), nameof(ReviewDecisionVisibility) }) OnPropertyChanged(name);
    }
    public bool CanSelect => !IsBusy;
    public bool CanFilterStatus => !IsBusy || _listLoading;
    public bool CanReviseDetail => !IsStaff && !IsBusy && Detail is not null;
    public bool CanResend => !IsStaff && !IsBusy && Detail?.Quotation.Status == "Sent" && _delivery?.CanResend == true;
    public string DeliveryLabel => _delivery is null ? "Chưa tải kết quả email." : "Email: " + (_delivery.State switch
    {
        "PENDING" => "Chờ gửi", "PROCESSING" => "Đang gửi", "SENT" => "Đã gửi", "FAILED" => "Gửi thất bại",
        "UNKNOWN" => "Chưa xác định đã gửi; gửi lại có thể trùng", "CANCELLED" => "Đã hủy gửi",
        "NOT_PUBLISHED" => "Chưa phát hành", _ => "Chưa xác minh"
    }) + (_delivery.ErrorCode switch
    {
        "DELIVERY_SETUP_REQUIRED" => " · Cần cấu hình bộ gửi email.",
        "PAYLOAD_UNAVAILABLE" => " · Cần quản trị viên kiểm tra keyring/nội dung email.",
        "PAYLOAD_VERSION_UNSUPPORTED" => " · Cần phiên bản ứng dụng hỗ trợ nội dung email này.",
        "CONTENT_POLICY_REVIEW_REQUIRED" => " · Nội dung cũ cần đối soát quy tắc tiền VND/giá cuối cùng; không tự gửi lại.",
        "LEASE_EXPIRED" => " · Lần gửi bị gián đoạn; không tự gửi lại.",
        "SMTP_REJECTED" => " · Máy chủ email từ chối.",
        "SMTP_OUTCOME_UNKNOWN" => " · Không tự gửi lại; kiểm tra hộp thư trước.",
        "NO_LONGER_ELIGIBLE" => " · Báo giá hết hạn, bị thay thế hoặc đã phản hồi.", _ => ""
    });
    public QuotationSummaryResponse? Selected
    {
        get => _selected;
        set
        {
            var previousId = _selected?.Id;
            if (!SetProperty(ref _selected, value)) return;
            if (value?.Id != previousId) ResetReturnReview();
            Detail = null;
            _delivery = null;
            _dispatchKey = _dispatchContext = null;
            OnPropertyChanged(nameof(CanOpenDetail));
            DetailCommand.NotifyCanExecuteChanged();
        }
    }
    public QuotationDetailResponse? Detail
    {
        get => _detail;
        private set
        {
            if (value?.Quotation.Id != _detail?.Quotation.Id || value?.Quotation.RowVersion != _detail?.Quotation.RowVersion
                || value?.Quotation.InternalReview?.Status != _detail?.Quotation.InternalReview?.Status)
                ResetReturnReview();
            SetProperty(ref _detail, value); NotifyPresentation();
        }
    }
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); NotifyPresentation(); } }
    private void NotifyPresentation()
    {
        foreach (var name in new[] { nameof(PageLabel), nameof(ListLoading), nameof(ListFailed), nameof(HasItems),
            nameof(ShowListState), nameof(ListStateTitle), nameof(ListStateHint), nameof(HasDetail), nameof(CanEditDetail), nameof(CanReviseDetail), nameof(CanResend), nameof(DeliveryLabel), nameof(CanSelect), nameof(CanOpenDetail),
            nameof(ReviewVisibility), nameof(ReviewStatus), nameof(ReturnedReason), nameof(CanSubmitReview), nameof(CanDecideReview), nameof(CanPublish), nameof(CanFilterStatus) }) OnPropertyChanged(name);
        OnPropertyChanged(nameof(SubmitReviewLabel)); OnPropertyChanged(nameof(ResubmissionNotice));
        NotifyReturnReview();
    }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SearchCommand { get; }
    public AsyncRelayCommand PreviousCommand { get; }
    public AsyncRelayCommand NextCommand { get; }
    public AsyncRelayCommand DetailCommand { get; }
    public AsyncRelayCommand SendCommand { get; }
    public AsyncRelayCommand DeliveryCommand { get; }
    private void NotifyCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged(); SearchCommand.NotifyCanExecuteChanged(); PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged(); DetailCommand.NotifyCanExecuteChanged();
        SendCommand.NotifyCanExecuteChanged(); DeliveryCommand.NotifyCanExecuteChanged();
    }
    private string? _appliedSearch, _appliedStatus;

    public Task ReloadPageAsync() => LoadAsync(_page);

    public Task LoadAsync(int page = 1) => LoadPageAsync(page, false);
    public Task ApplyStatusFilterAsync() => LoadPageAsync(1, true);

    private async Task LoadPageAsync(int page, bool supersedeListRead)
    {
        if (IsBusy && !(supersedeListRead && _listLoading))
        {
            if (supersedeListRead) _pendingFilter = true;
            return;
        }
        var revision = ++_listReadRevision;
        var search = Search;
        var status = Status;
        if (search != _appliedSearch || status != _appliedStatus) page = 1;
        _listLoading = true; _listFailed = false;
        IsBusy = true; NotifyCommands(); Message = "Đang tải báo giá…";
        try
        {
            var response = await _api.GetPageAsync(new() { Page = page, PageSize = 25, Search = search, Status = status });
            if (revision != _listReadRevision) return;
            Items.Clear(); Selected = null; Detail = null;
            foreach (var item in response.Items) Items.Add(item);
            _page = response.Page; _total = response.TotalCount;
            _appliedSearch = search;
            _appliedStatus = status;
            _loaded = true;
            Message = Items.Count == 0 ? "Không có báo giá phù hợp." : $"Đã tải {Items.Count} báo giá.";
        }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException)
        {
            if (revision != _listReadRevision) return;
            // Clear data and metadata together after failed filtering/paging.
            Items.Clear(); Selected = null; Detail = null; _page = 1; _total = 0;
            _listFailed = true;
            Message = e is AuthenticationApiException ? e.Message : "Không tải được báo giá. Kiểm tra kết nối và thử lại.";
        }
        finally { if (revision == _listReadRevision) { _listLoading = false; IsBusy = false; NotifyCommands(); } }
    }
    public async Task LoadDetailAsync()
    {
        if (IsBusy || Selected is null) return;
        var id = Selected.Id;
        IsBusy = true; NotifyCommands(); Detail = null; Message = "Đang tải chi tiết…";
        try
        {
            var response = await _api.GetByIdAsync(id);
            if (Selected?.Id == id) { ApplyDetail(response); Message = "Đã tải chi tiết báo giá."; }
        }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException)
        { Message = e is AuthenticationApiException ? e.Message : "Không tải được chi tiết. Vui lòng thử lại."; }
        finally { await FinishOperationAsync(); }
    }
    public async Task DispatchAsync(bool resend, bool confirmPossibleDuplicate = false)
    {
        if (IsBusy || Detail is null || (!resend && !CanPublish)
            || (resend && !CanResend)) return;
        var quote = Detail.Quotation;
        var context = $"{quote.Id}:{quote.RowVersion}:{resend}:{confirmPossibleDuplicate}";
        if (_dispatchContext != context) { _dispatchContext = context; _dispatchKey = Guid.NewGuid().ToString("N"); }
        IsBusy = true; NotifyCommands(); Message = resend ? "Đang yêu cầu gửi lại…" : "Đang phát hành báo giá…";
        try
        {
            var response = await _api.DispatchAsync(quote.Id, new() { RowVersion = quote.RowVersion,
                ConfirmPossibleDuplicate = confirmPossibleDuplicate }, _dispatchKey!, resend);
            ApplyDetail(response.Detail); _delivery = response.Delivery; _dispatchKey = _dispatchContext = null;
            Message = "Đã ghi nhận yêu cầu email. Kết quả gửi được theo dõi riêng; bấm Kiểm tra email để cập nhật.";
        }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        { Message = e is AuthenticationApiException or NotSupportedException ? e.Message : "Chưa xác định kết quả. Giữ nội dung và cùng command key khi thử lại; kiểm tra trạng thái trước."; }
        finally { await FinishOperationAsync(); }
    }
    public async Task ReviewAsync(string action)
    {
        if (action is not ("submit" or "approve" or "return")) return;
        if (Detail is not { } detail || (action == "submit" ? !CanSubmitReview : !CanDecideReview)) return;
        if (action == "return" && !IsReturnReviewOpen)
        {
            BeginReturnReview();
            return;
        }
        if (action == "return" && QuotationReviewValidation.ReasonError(ReviewReason) is { } error)
        {
            _validateReviewReason = true; NotifyReturnReview();
            Message = error; return;
        }

        IsBusy = true;
        NotifyCommands();
        try
        {
            object input = action == "return"
                ? new ReturnInternalReviewRequest { RowVersion = detail.Quotation.RowVersion, Reason = ReviewReason.Trim() }
                : new InternalReviewVersionRequest { RowVersion = detail.Quotation.RowVersion };
            ApplyDetail(await _api.ReviewAsync(detail.Quotation.Id, action, input, Guid.NewGuid().ToString("N")));
            ResetReturnReview();
            Message = "Đã cập nhật duyệt nội bộ.";
        }
        catch (AuthenticationApiException e) when (e.StatusCode == System.Net.HttpStatusCode.Conflict)
        { Message = "Hồ sơ vừa thay đổi. Đóng rồi mở lại chi tiết để tải lại dữ liệu."; }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException)
        { Message = e.Message; }
        finally { await FinishOperationAsync(); }
    }

    private async Task LoadDeliveryAsync()
    {
        if (IsStaff || IsBusy || Detail is null) return;
        IsBusy = true; NotifyCommands();
        try
        {
            var id = Detail.Quotation.Id;
            ApplyDetail(await _api.GetByIdAsync(id)); // worker sent_at advances RowVersion; resend needs the fresh version.
            _delivery = await _api.GetDeliveryAsync(id); Message = "Đã tải trạng thái email.";
        }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        { Message = e is AuthenticationApiException or NotSupportedException ? e.Message : "Chưa tải được kết quả email. Chi tiết báo giá được giữ nguyên."; }
        finally { await FinishOperationAsync(); }
    }

    private async Task FinishOperationAsync()
    {
        IsBusy = false;
        NotifyCommands();
        if (!_pendingFilter) return;
        _pendingFilter = false;
        await LoadPageAsync(1, true);
    }

    private void ApplyDetail(QuotationDetailResponse response)
    {
        var summary = response.Quotation;
        var old = Items.FirstOrDefault(q => q.Id == summary.Id);
        if (old is not null && old != summary)
        {
            var index = Items.IndexOf(old); Items[index] = summary;
            Selected = summary;
        }
        Detail = response;
    }
}
