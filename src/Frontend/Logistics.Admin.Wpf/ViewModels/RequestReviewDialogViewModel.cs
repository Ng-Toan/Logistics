using System.Globalization;
using System.Net;
using System.ComponentModel.DataAnnotations;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class RequestReviewDialogViewModel : BaseViewModel
{
    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");
    private readonly RequestReviewCoordinator _coordinator;
    private string _reason = "", _error = "", _previewError = "";
    private bool _busy, _ack, _requiresReload, _ackChallenge, _previewLoading;
    private IReadOnlyList<TransportRequestReviewWarning> _warnings = [];
    private FastTrackPricingPreviewResponse? _pricingPreview;
    private long? _selectedVehicleTypeId;
    private long _previewVersion;
    private CancellationTokenSource? _previewCts;
    public RequestReviewTarget Target { get; }
    public RequestReviewAction Action { get; }
    public IReadOnlyList<RoutePricingVehicle> Vehicles { get; }
    public event Action? Succeeded;

    public RequestReviewDialogViewModel(
        RequestReviewCoordinator coordinator,
        RequestReviewTarget target,
        RequestReviewAction action,
        IReadOnlyList<TransportRequestReviewWarning>? warnings = null,
        IReadOnlyList<RoutePricingVehicle>? vehicles = null,
        long? defaultVehicleTypeId = null)
    {
        _coordinator = coordinator;
        Target = target;
        Action = action;
        _warnings = action == RequestReviewAction.Approve ? warnings ?? [] : [];
        Vehicles = vehicles ?? [];
        _selectedVehicleTypeId = defaultVehicleTypeId;
        if (action == RequestReviewAction.Reject) _reason = coordinator.ReasonDraft(target.Id);
        ConfirmCommand = new AsyncRelayCommand(ConfirmAsync, () => CanConfirm);
        ReloadPreviewCommand = new AsyncRelayCommand(LoadFastTrackPreviewAsync, () => IsFastTrackApprove && !IsBusy && !IsPreviewLoading);
    }

    public AsyncRelayCommand ConfirmCommand { get; }
    public AsyncRelayCommand ReloadPreviewCommand { get; }
    public string Title => Action switch { RequestReviewAction.Approve => "Chấp nhận yêu cầu", RequestReviewAction.Reject => "Từ chối yêu cầu", _ => "Xóa nháp" };
    public string Heading => $"{Title} {Target.Code}";
    public string Description => Action switch
    {
        RequestReviewAction.Approve when Target.IsFastTrack =>
            "Đơn theo Hợp đồng nguyên tắc sẽ được khóa giá theo biểu giá hiện hành và chuyển thẳng sang Sẵn sàng điều phối (bỏ qua báo giá và cọc).",
        RequestReviewAction.Approve => "Yêu cầu sẽ chuyển sang Đã duyệt. Hãy xem các cảnh báo trước khi xác nhận.",
        RequestReviewAction.Reject => "Nhập lý do từ chối từ 5–500 ký tự, có chữ cái, để lưu cùng quyết định.",
        _ => "Yêu cầu sẽ được xóa khỏi danh sách; dữ liệu vẫn được giữ trong hệ thống." + (Target.RequestType == "Redelivery" ? " Lượng giữ chỗ nguồn sẽ được giải phóng." : "")
    };
    public string ConfirmText => Action == RequestReviewAction.Reject ? "Xác nhận từ chối" : Action == RequestReviewAction.Approve ? "Xác nhận chấp nhận" : "Xóa nháp";
    public bool IsReject => Action == RequestReviewAction.Reject;
    public bool IsFastTrackApprove => Action == RequestReviewAction.Approve && Target.IsFastTrack;
    public bool HasVehicles => Vehicles.Count > 0;
    public bool IsPreviewLoading
    {
        get => _previewLoading;
        private set
        {
            if (SetProperty(ref _previewLoading, value))
            {
                ReloadPreviewCommand.NotifyCanExecuteChanged();
                Notify();
            }
        }
    }
    public string PreviewError { get => _previewError; private set => SetProperty(ref _previewError, value); }
    public FastTrackPricingPreviewResponse? PricingPreview
    {
        get => _pricingPreview;
        private set
        {
            if (SetProperty(ref _pricingPreview, value))
            {
                OnPropertyChanged(nameof(HasPricingPreview));
                OnPropertyChanged(nameof(PricingSummaryText));
                Notify();
            }
        }
    }
    public bool HasPricingPreview => _pricingPreview is not null;
    public string PricingSummaryText => _pricingPreview is not { } p
        ? ""
        : $"HĐNT: {p.FrameworkAgreementNumber}\n" +
          $"Loại xe: {p.VehicleTypeName}\n" +
          $"Quãng đường: {p.RouteBasis.DistanceKm:0.##} km\n" +
          $"Cước cơ bản: {p.RouteBasis.FareVnd.ToString("N0", Vietnamese)} VND\n" +
          $"Điểm dừng thêm ({p.RouteBasis.ExtraStops}): {(p.RouteBasis.ExtraStops * p.RouteBasis.ExtraStopVnd).ToString("N0", Vietnamese)} VND\n" +
          $"Bốc/dỡ ({p.RouteBasis.Handling?.TotalVnd.ToString("N0", Vietnamese) ?? "0"} VND)\n" +
          $"Tổng thanh toán dự kiến (khóa khi duyệt): {p.TotalAmount.ToString("N0", Vietnamese)} VND";

    public long? SelectedVehicleTypeId
    {
        get => _selectedVehicleTypeId;
        set
        {
            if (SetProperty(ref _selectedVehicleTypeId, value) && IsFastTrackApprove)
            {
                PricingPreview = null;
                _ = LoadFastTrackPreviewAsync();
            }
        }
    }

    public string Reason
    {
        get => _reason;
        set
        {
            if (SetProperty(ref _reason, value))
            {
                if (IsReject) _coordinator.RememberReason(Target.Id, value);
                OnPropertyChanged(nameof(ReasonCounter));
                OnPropertyChanged(nameof(ReasonError));
                Notify();
            }
        }
    }
    public string ReasonCounter => $"{Reason.Trim().Length}/500";
    public string ReasonError
    {
        get
        {
            if (!IsReject) return "";
            var input = new RejectTransportRequestRequest { Reason = Reason };
            var errors = new List<ValidationResult>();
            Validator.TryValidateProperty(input.Reason,
                new ValidationContext(input) { MemberName = nameof(input.Reason) }, errors);
            return errors.FirstOrDefault()?.ErrorMessage ?? "";
        }
    }
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
            {
                OnPropertyChanged(nameof(CanCancel));
                ReloadPreviewCommand.NotifyCanExecuteChanged();
                Notify();
            }
        }
    }
    public bool CanCancel => !IsBusy;
    public string Error { get => _error; private set => SetProperty(ref _error, value); }
    public string WarningText => string.Join("\n\n", _warnings.Select(w => w.Message));
    public bool HasWarnings => _warnings.Count > 0;
    public bool NeedsAcknowledgment => Action == RequestReviewAction.Approve && _warnings.Any(w => w.Code == "OutsideServiceArea");
    public bool Acknowledgment { get => _ack; set { if (SetProperty(ref _ack, value)) Notify(); } }
    public bool CanConfirm => !IsBusy && !_requiresReload
        && (!IsReject || ReasonError.Length == 0)
        && (!NeedsAcknowledgment || Acknowledgment)
        && (!IsFastTrackApprove || (!IsPreviewLoading && _pricingPreview is not null && !string.IsNullOrWhiteSpace(_pricingPreview.RoutePricingReceipt)));
    private void Notify() { OnPropertyChanged(nameof(CanConfirm)); ConfirmCommand.NotifyCanExecuteChanged(); }

    public void CancelPreview()
    {
        _previewVersion++;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
    }

    public async Task LoadFastTrackPreviewAsync()
    {
        if (!IsFastTrackApprove || IsBusy) return;
        CancelPreview();
        var version = ++_previewVersion;
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        IsPreviewLoading = true;
        PreviewError = "";
        PricingPreview = null;
        try
        {
            var preview = await _coordinator.PreviewFastTrackPricingAsync(Target.Id, SelectedVehicleTypeId, cts.Token);
            if (version != _previewVersion || cts.IsCancellationRequested) return;
            PricingPreview = preview;
            if (_selectedVehicleTypeId is null)
            {
                _selectedVehicleTypeId = preview.VehicleTypeId;
                OnPropertyChanged(nameof(SelectedVehicleTypeId));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (AuthenticationApiException e)
        {
            if (version != _previewVersion) return;
            PreviewError = e.Message;
        }
        catch (Exception)
        {
            if (version != _previewVersion) return;
            PreviewError = "Không tải được báo giá duyệt nhanh. Hãy chọn loại xe hoặc thử tải lại.";
        }
        finally
        {
            if (version == _previewVersion)
            {
                IsPreviewLoading = false;
            }
        }
    }

    public async Task ConfirmAsync()
    {
        if (!CanConfirm) return;
        IsBusy = true;
        Error = "";
        try
        {
            await _coordinator.ExecuteAsync(
                Target,
                Action,
                Reason.Trim(),
                Acknowledgment,
                IsFastTrackApprove ? _pricingPreview?.RoutePricingReceipt : null);
            Succeeded?.Invoke();
        }
        catch (AuthenticationApiException e)
        {
            if (e.Code == "OutsideWarningAcknowledgmentRequired" && Action == RequestReviewAction.Approve && !_ackChallenge)
            {
                _ackChallenge = true;
                _warnings = e.Warnings;
                Acknowledgment = false;
                OnPropertyChanged(nameof(WarningText));
                OnPropertyChanged(nameof(HasWarnings));
                OnPropertyChanged(nameof(NeedsAcknowledgment));
                Error = "Có cảnh báo mới từ máy chủ. Hãy xem và xác nhận trước khi tiếp tục.";
            }
            else
            {
                _requiresReload = e.OutcomeUnknown || e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || e.Code == "OutsideWarningAcknowledgmentRequired";
                if (_requiresReload) _coordinator.RequireRefresh(Target.Id);
                if (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) _coordinator.Deny(Target.Id);
                Error = e.OutcomeUnknown
                    ? "Chưa xác định được kết quả. Đóng hộp thoại và Làm mới để đối chiếu trạng thái; không gửi lại lúc này."
                    : e.StatusCode == HttpStatusCode.NotFound
                        ? "Yêu cầu không còn truy cập được. Đóng hộp thoại và Làm mới danh sách."
                        : e.StatusCode == HttpStatusCode.Conflict
                            ? "Yêu cầu hoặc biểu giá đã thay đổi. Đóng hộp thoại và Làm mới trước quyết định tiếp."
                            : e.Message;
                if (e.ValidationErrors?.Count > 0)
                    Error = string.Join("\n", e.ValidationErrors.Values.SelectMany(v => v)) + (_requiresReload ? "\nĐóng hộp thoại và Làm mới trước khi tiếp tục." : "");
            }
        }
        catch (Exception)
        {
            _requiresReload = true;
            _coordinator.RequireRefresh(Target.Id);
            Error = "Chưa nhận được kết quả chắc chắn. Đóng hộp thoại và Làm mới để đối chiếu trước khi thao tác tiếp.";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
