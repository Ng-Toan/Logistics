using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Windows.Data;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class TripAssignmentViewModel : BaseViewModel, IDisposable
{
    private readonly ITripApiClient api;
    private readonly bool admin;
    private readonly bool managing;
    private CancellationTokenSource? load;
    private int generation;
    private bool disposed, busy, writing, needsReload = true, unknown, onlyEligible;
    private long tripId;
    private TripDetailResponse? detail;
    private TripPlanningReadResponse? saved;
    private PlanningResult? preview;
    private DriverCandidateRow? selected;
    private string message = "Tải chuyến để xem kế hoạch và phân công.";

    public TripAssignmentViewModel(ITripApiClient api, bool isAdmin, bool canManage = true)
    {
        this.api = api; admin = isAdmin; managing = canManage;
        CandidateView = CollectionViewSource.GetDefaultView(Candidates);
        CandidateView.Filter = item => item is DriverCandidateRow row && (!OnlyEligible || row.Eligible);
        ReloadCommand = new(() => ReloadAsync(), () => !IsBusy);
        PreviewCommand = new(PreviewAsync, () => CanPreview);
    }
    public ObservableCollection<DriverCandidateRow> Candidates { get; } = [];
    public ObservableCollection<AssignmentHistoryRow> History { get; } = [];
    public ICollectionView CandidateView { get; }
    public AsyncRelayCommand ReloadCommand { get; }
    public AsyncRelayCommand PreviewCommand { get; }
    public long TripId => tripId;
    public TripDetailResponse? Detail => detail;
    public TripPlanningReadResponse? Saved => saved;
    public PlanningResult? Preview => preview;
    public bool ShowAdmin => admin;
    public bool ShowManagement => admin && managing;
    public bool IsBusy => busy;
    public bool NeedsReload => needsReload;
    public bool OutcomeUnknown => unknown;
    public bool HasPreview => preview is not null;
    public bool Changed { get; private set; }
    public string Message => message;
    public string TripCode => detail?.Trip.TripCode ?? "Đang tải chuyến…";
    public string Subtitle => detail is null ? "" : $"{detail.Trip.RequestCode} · {detail.Trip.CustomerName} · {TripPresentation.Status(detail.Trip.Status)}";
    public string Manifest => detail is null ? "" : string.Join("\n", detail.Stops.Select(s => $"{s.SequenceNumber:00} · {(s.StopType == "Pickup" ? "Lấy" : "Giao")} · {s.Address}"))
        + "\n" + string.Join("\n", detail.CargoLots.Select(l => $"{l.CargoName} · {l.Quantity} {l.Unit} · {l.WeightKg} kg"));
    public string Legacy => detail is null ? "" : $"Thời gian đã lưu (lịch sử): {TripPresentation.Time(detail.Trip.PlannedStartAt)} → {TripPresentation.Time(detail.Trip.PlannedEndAt)}. Không dùng giờ kết thúc này làm mốc chiếm lịch mới.";
    public PlanPresentation? SavedPresentation => saved?.Plan is { } plan ? new(plan) : null;
    public PlanPresentation? PreviewPresentation => preview is null ? null : new(preview);
    public string PlanState => !admin ? "Các mốc kế hoạch có trong thông tin chuyến. Chỉ Admin được xem/lưu kế hoạch chi tiết và phân công."
        : saved is null ? "Chưa tải được kế hoạch." : saved.IsCurrent && saved.Plan is not null ? "Bản kế hoạch đã lưu · đang áp dụng"
        : "Chưa có kế hoạch tính toán hiện hành. " + string.Join(" ", saved.Issues.Select(i => i.Message));
    public string CurrentAssignment => History.FirstOrDefault(h => h.Source.IsCurrent) is { } current
        ? $"{current.Driver} · {current.Assigned}" : detail?.Trip.CurrentDriverName ?? "Chưa có phân công hiện tại.";
    public bool OnlyEligible { get => onlyEligible; set { if (SetProperty(ref onlyEligible, value)) CandidateView.Refresh(); } }
    public DriverCandidateRow? SelectedCandidate { get => selected; set { if (SetProperty(ref selected, value)) Notify(); } }
    private bool Waiting => detail?.Trip.Status == "WaitingAssignment" && detail.Trip.CurrentDriverId is null;
    public bool CanPreview => ShowManagement && Waiting && detail?.CanEditPlannedTime == true && !busy && !needsReload && !disposed;
    public bool CanEditTime => CanPreview;
    public string PlanningHint => busy ? "Đang xử lý. Vui lòng chờ." : needsReload ? "Cần làm mới dữ liệu trước khi lập/lưu kế hoạch."
        : !Waiting || detail?.CanEditPlannedTime != true ? "Chỉ sửa kế hoạch trước khi phân công và khi chuyến còn cho phép cập nhật giờ."
        : preview is null ? "Xem trước phương án từ giờ bắt đầu đã lưu; sau đó kiểm tra và xác nhận lưu."
        : preview.Outcome != "Calculated" || preview.StartAt is null ? "Phương án chưa đủ căn cứ. Xem các lý do cần xử lý."
        : "Kiểm tra bản xem trước và xác nhận lưu. Chỉ bản đã lưu mới được dùng để phân công.";
    public bool CanSave => CanPreview && preview?.Outcome == "Calculated" && preview.StartAt is not null && saved is not null;
    public bool CanAssign => ShowManagement && Waiting && detail?.CancellationOption == null && !busy && !needsReload && !disposed && saved is { IsCurrent: true, Plan: not null }
        && preview is null && selected?.Eligible == true && detail?.Trip.RowVersion == saved.RowVersion;
    public string AssignmentHint => !ShowManagement ? "Chỉ Admin có quyền phân công."
        : busy ? "Đang xử lý. Vui lòng chờ." : needsReload ? "Cần tải lại và xem xét dữ liệu trước khi xác nhận."
        : detail?.CancellationOption is { } option ? $"Hợp đồng {option.AgreementNumber} · {option.Status}. Mở chi tiết chuyến để hủy chuyến và đơn hoặc chờ hợp đồng có hiệu lực."
        : !Waiting ? "Chuyến không còn chờ phân công." : saved is not { IsCurrent: true, Plan: not null } ? "Cần xem trước và lưu kế hoạch hiện hành."
        : preview is not null ? "Bản xem trước chưa được lưu. Hãy lưu phương án hoặc làm mới để dùng lại bản đã lưu."
        : selected is null ? "Chọn một tài xế để xem điều kiện và xác nhận." : !selected.Valid ? "Phản hồi đánh giá không hợp lệ. Hãy làm mới; chưa thể xác nhận phân công." : !selected.Eligible ? "Tài xế chưa đáp ứng điều kiện nhận chuyến. Xem các điều kiện không đạt và dữ liệu cần bổ sung."
        : "Backend sẽ kiểm lại điều kiện và phiên bản khi phân công.";
    public string Confirmation => $"Chuyến {TripCode}\n{Subtitle}\nTài xế: {selected?.Code} · {selected?.Name}\n" +
        $"Bắt đầu: {SavedPresentation?.Start}\nHoàn tất thực hiện: {SavedPresentation?.Completion}\nChiếm lịch đến (gồm dự phòng): {SavedPresentation?.Occupied}\n{selected?.Warnings}";

    public async Task SelectTripAsync(long id)
    {
        if (writing || disposed) return;
        tripId = id;
        await ReloadAsync();
    }
    public async Task ReloadAsync()
    {
        if (writing || disposed || tripId <= 0) return;
        load?.Cancel(); load?.Dispose(); load = new();
        var token = load.Token; var current = ++generation; var id = tripId;
        busy = true; needsReload = true; selected = null; preview = null; saved = null; detail = null;
        Candidates.Clear(); History.Clear(); message = "Đang tải chuyến, kế hoạch và điều kiện phân công…"; Notify();
        try
        {
            var incoming = await api.GetAsync(id, token);
            if (!Current(current, id)) return;
            detail = incoming;
            if (admin)
            {
                var planTask = api.PlanningAsync(id, token); var historyTask = api.AssignmentHistoryAsync(id, token);
                await Task.WhenAll(planTask, historyTask);
                if (!Current(current, id)) return;
                saved = await planTask;
                foreach (var item in await historyTask) History.Add(new(item));
                if (saved.RowVersion != detail.Trip.RowVersion)
                { message = "Chuyến thay đổi trong lúc tải. Hãy làm mới và xem xét lại."; return; }
                if (managing && Waiting && detail.CancellationOption == null)
                {
                    var rows = await api.CandidatesAsync(id, token);
                    if (!Current(current, id)) return;
                    foreach (var item in rows) Candidates.Add(new(item));
                }
            }
            needsReload = false;
            message = detail.CancellationOption is { } option
                ? $"Hợp đồng {option.AgreementNumber} · {option.Status}. Không thể phân công lần đầu."
                : unknown ? "Đã đọc lại trạng thái, kế hoạch và lịch sử. Hãy kiểm tra kết quả trước khi quyết định tiếp." : "Đã tải thông tin chuyến.";
            unknown = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (Current(current, id)) message = TripErrorMessage.From(ex) + " Nhấn Làm mới để thử tải lại."; }
        finally { if (Current(current, id)) { busy = false; Notify(); } }
    }
    public async Task PreviewAsync()
    {
        if (!CanPreview) return;
        var current = generation; var id = tripId; busy = true; preview = null; Notify();
        try
        {
            var result = await api.PlanningPreviewAsync(id, load?.Token ?? default);
            if (!Current(current, id)) return;
            preview = result;
            message = result.Outcome == "Calculated" ? "Đây là bản xem trước, CHƯA LƯU. Kiểm tra phương án trước khi xác nhận lưu."
                : "Chưa đủ căn cứ tính phương án. " + string.Join(" ", result.Issues.Select(i => i.Message));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (Current(current, id)) message = TripErrorMessage.From(ex); }
        finally { if (Current(current, id)) { busy = false; Notify(); } }
    }
    public Task SavePlanAsync()
    {
        if (!CanSave) return Task.CompletedTask;
        var input = new ApplyTripPlanInput(saved!.RowVersion, preview!.Basis, preview.StartAt!.Value);
        return WriteAsync(() => api.ApplyPlanningAsync(tripId, input, load?.Token ?? default), "Đã lưu kế hoạch và tải lại thông tin mới nhất.");
    }
    public Task AssignAsync()
    {
        if (!CanAssign) return Task.CompletedTask;
        var id = tripId; var driver = selected!.DriverId; var version = saved!.RowVersion; var basis = saved.Plan!.Basis;
        return WriteAsync(() => api.AssignAsync(id, driver, version, basis, selected.Source.ChainBasis ?? "", load?.Token ?? default), "Backend đã xác nhận phân công; trạng thái và lịch sử đã được đọc lại.");
    }
    private async Task WriteAsync(Func<Task> action, string success)
    {
        writing = busy = true; message = "Đang gửi yêu cầu. Không gửi lại thao tác khi chưa rõ kết quả."; Notify();
        try
        {
            await action();
            if (disposed) return;
            Changed = true; writing = busy = false;
            await ReloadAsync();
            if (!needsReload) message = success;
        }
        catch (Exception ex)
        {
            if (disposed) return;
            needsReload = true; selected = null; preview = null; Candidates.Clear();
            unknown = ex is not AuthenticationApiException error || error.OutcomeUnknown || error.IsTimeout;
            message = TripErrorMessage.From(ex) + (ex is AuthenticationApiException { StatusCode: HttpStatusCode.Conflict }
                ? " Dữ liệu đã thay đổi. Bạn cần làm mới và xác nhận lại; thao tác cũ không được tự gửi lại."
                : unknown ? " Chưa xác định kết quả ghi. Cần làm mới trạng thái và lịch sử trước khi thử tiếp." : " Hãy làm mới và kiểm tra lại điều kiện.");
        }
        finally { writing = busy = false; if (!disposed) Notify(); }
    }
    private bool Current(int value, long id) => !disposed && value == generation && id == tripId;
    private void Notify()
    {
        OnPropertyChanged(string.Empty); ReloadCommand.NotifyCanExecuteChanged(); PreviewCommand.NotifyCanExecuteChanged();
    }
    public void Dispose()
    {
        disposed = true; generation++; load?.Cancel(); load?.Dispose(); load = null;
    }
}
