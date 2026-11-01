using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;
namespace Logistics.Admin.Wpf.ViewModels;
public sealed class QuotationListViewModel : BaseViewModel
{
    private readonly IQuotationApiClient _api;
    private string _search = "", _status = "", _message = "Chưa tải báo giá.";
    private int _page = 1;
    private long _total;
    private bool _busy;
    private bool _listLoading, _listFailed, _loaded;
    private QuotationSummaryResponse? _selected;
    private QuotationDetailResponse? _detail;
    private QuotationDeliveryResponse? _delivery;
    private string? _dispatchKey, _dispatchContext;
    public QuotationListViewModel(IQuotationApiClient api)
    {
        _api = api;
        RefreshCommand = new(async () => await LoadAsync(1), () => !IsBusy);
        PreviousCommand = new(async () => await LoadAsync(_page - 1), () => !IsBusy && _page > 1);
        NextCommand = new(async () => await LoadAsync(_page + 1), () => !IsBusy && (long)_page * 25 < _total);
        DetailCommand = new(LoadDetailAsync, () => !IsBusy && Selected is not null);
        SendCommand = new(() => DispatchAsync(false), () => CanEditDetail);
        DeliveryCommand = new(LoadDeliveryAsync, () => !IsBusy && Detail is not null);
    }
    public ObservableCollection<QuotationSummaryResponse> Items { get; } = [];
    public string[] Statuses { get; } = ["", "Draft", "Sent", "Accepted", "Rejected", "RevisionRequested", "Superseded"];
    public string Search { get => _search; set => SetProperty(ref _search, value); }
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
    public bool CanEditDetail => !IsBusy && Detail?.Quotation.Status == "Draft";
    public bool CanSelect => !IsBusy;
    public bool CanReviseDetail => !IsBusy && Detail is not null;
    public bool CanResend => !IsBusy && Detail?.Quotation.Status == "Sent" && _delivery?.CanResend == true;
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
        set { if (SetProperty(ref _selected, value)) { Detail = null; _delivery = null; _dispatchKey = _dispatchContext = null; DetailCommand.NotifyCanExecuteChanged(); } }
    }
    public QuotationDetailResponse? Detail { get => _detail; private set { SetProperty(ref _detail, value); NotifyPresentation(); } }
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); NotifyPresentation(); } }
    private void NotifyPresentation()
    {
        foreach (var name in new[] { nameof(PageLabel), nameof(ListLoading), nameof(ListFailed), nameof(HasItems),
            nameof(ShowListState), nameof(ListStateTitle), nameof(ListStateHint), nameof(HasDetail), nameof(CanEditDetail), nameof(CanReviseDetail), nameof(CanResend), nameof(DeliveryLabel), nameof(CanSelect) }) OnPropertyChanged(name);
    }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand PreviousCommand { get; }
    public AsyncRelayCommand NextCommand { get; }
    public AsyncRelayCommand DetailCommand { get; }
    public AsyncRelayCommand SendCommand { get; }
    public AsyncRelayCommand DeliveryCommand { get; }
    private void NotifyCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged(); PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged(); DetailCommand.NotifyCanExecuteChanged();
        SendCommand.NotifyCanExecuteChanged(); DeliveryCommand.NotifyCanExecuteChanged();
    }
    public async Task LoadAsync(int page = 1)
    {
        if (IsBusy) return;
        _listLoading = true; _listFailed = false;
        IsBusy = true; NotifyCommands(); Message = "Đang tải báo giá…";
        try
        {
            var response = await _api.GetPageAsync(new() { Page = page, PageSize = 25, Search = Search, Status = Status });
            Items.Clear(); Selected = null; Detail = null;
            foreach (var item in response.Items) Items.Add(item);
            _page = response.Page; _total = response.TotalCount;
            _loaded = true;
            Message = Items.Count == 0 ? "Không có báo giá phù hợp." : $"Đã tải {Items.Count} báo giá.";
        }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException)
        {
            // Clear data and metadata together after failed filtering/paging.
            Items.Clear(); Selected = null; Detail = null; _page = 1; _total = 0;
            _listFailed = true;
            Message = e is AuthenticationApiException ? e.Message : "Không tải được báo giá. Kiểm tra kết nối và thử lại.";
        }
        finally { _listLoading = false; IsBusy = false; NotifyCommands(); }
    }
    private async Task LoadDetailAsync()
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
        finally { IsBusy = false; NotifyCommands(); }
    }
    public async Task DispatchAsync(bool resend, bool confirmPossibleDuplicate = false)
    {
        if (IsBusy || Detail is null || (!resend && Detail.Quotation.Status != "Draft")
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
        finally { IsBusy = false; NotifyCommands(); }
    }
    private async Task LoadDeliveryAsync()
    {
        if (IsBusy || Detail is null) return;
        IsBusy = true; NotifyCommands();
        try
        {
            var id = Detail.Quotation.Id;
            ApplyDetail(await _api.GetByIdAsync(id)); // worker sent_at advances RowVersion; resend needs the fresh version.
            _delivery = await _api.GetDeliveryAsync(id); Message = "Đã tải trạng thái email.";
        }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        { Message = e is AuthenticationApiException or NotSupportedException ? e.Message : "Chưa tải được kết quả email. Chi tiết báo giá được giữ nguyên."; }
        finally { IsBusy = false; NotifyCommands(); }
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
