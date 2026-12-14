using System.Net;
using System.ComponentModel.DataAnnotations;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class RequestReviewDialogViewModel : BaseViewModel
{
    private readonly RequestReviewCoordinator _coordinator;
    private string _reason="",_error="";private bool _busy,_ack,_requiresReload,_ackChallenge;
    private IReadOnlyList<TransportRequestReviewWarning> _warnings=[];
    public RequestReviewTarget Target {get;}
    public RequestReviewAction Action {get;}
    public event Action? Succeeded;
    public RequestReviewDialogViewModel(RequestReviewCoordinator coordinator,RequestReviewTarget target,RequestReviewAction action,IReadOnlyList<TransportRequestReviewWarning>? warnings=null)
    {
        _coordinator=coordinator;Target=target;Action=action;_warnings=action==RequestReviewAction.Approve?warnings??[]:[];
        if(action==RequestReviewAction.Reject)_reason=coordinator.ReasonDraft(target.Id);
        ConfirmCommand=new AsyncRelayCommand(ConfirmAsync,()=>CanConfirm);
    }
    public AsyncRelayCommand ConfirmCommand {get;}
    public string Title=>Action switch {RequestReviewAction.Approve=>"Chấp nhận yêu cầu",RequestReviewAction.Reject=>"Từ chối yêu cầu",_=>"Xóa nháp"};
    public string Heading=>$"{Title} {Target.Code}";
    public string Description=>Action switch {
        RequestReviewAction.Approve=>"Yêu cầu sẽ chuyển sang Đã duyệt. Hãy xem các cảnh báo trước khi xác nhận.",
        RequestReviewAction.Reject=>"Nhập lý do từ chối từ 5–500 ký tự, có chữ cái, để lưu cùng quyết định.",
        _=>"Yêu cầu sẽ được xóa khỏi danh sách; dữ liệu vẫn được giữ trong hệ thống."+(Target.RequestType=="Redelivery"?" Lượng giữ chỗ nguồn sẽ được giải phóng.":"")};
    public string ConfirmText=>Action==RequestReviewAction.Reject?"Xác nhận từ chối":Action==RequestReviewAction.Approve?"Xác nhận chấp nhận":"Xóa nháp";
    public bool IsReject=>Action==RequestReviewAction.Reject;
    public string Reason {get=>_reason;set{if(SetProperty(ref _reason,value)){if(IsReject)_coordinator.RememberReason(Target.Id,value);OnPropertyChanged(nameof(ReasonCounter));OnPropertyChanged(nameof(ReasonError));Notify();}}}
    public string ReasonCounter=>$"{Reason.Trim().Length}/500";
    public string ReasonError
    {
        get
        {
            if (!IsReject) return "";
            // Use the API contract's property validators, including its trim normalization.
            var input = new RejectTransportRequestRequest { Reason = Reason };
            var errors = new List<ValidationResult>();
            Validator.TryValidateProperty(input.Reason,
                new ValidationContext(input) { MemberName = nameof(input.Reason) }, errors);
            return errors.FirstOrDefault()?.ErrorMessage ?? "";
        }
    }
    public bool IsBusy {get=>_busy;private set{if(SetProperty(ref _busy,value)){OnPropertyChanged(nameof(CanCancel));Notify();}}}
    public bool CanCancel=>!IsBusy;
    public string Error {get=>_error;private set=>SetProperty(ref _error,value);}
    public string WarningText=>string.Join("\n\n",_warnings.Select(w=>w.Message));
    public bool HasWarnings=>_warnings.Count>0;
    public bool NeedsAcknowledgment=>Action==RequestReviewAction.Approve&&_warnings.Any(w=>w.Code=="OutsideServiceArea");
    public bool Acknowledgment {get=>_ack;set{if(SetProperty(ref _ack,value))Notify();}}
    public bool CanConfirm=>!IsBusy&&!_requiresReload&&(!IsReject||ReasonError.Length==0)&&(!NeedsAcknowledgment||Acknowledgment);
    private void Notify(){OnPropertyChanged(nameof(CanConfirm));ConfirmCommand.NotifyCanExecuteChanged();}
    public async Task ConfirmAsync()
    {
        if(!CanConfirm)return;
        IsBusy=true;Error="";
        try{await _coordinator.ExecuteAsync(Target,Action,Reason.Trim(),Acknowledgment);Succeeded?.Invoke();}
        catch(AuthenticationApiException e)
        {
            if(e.Code=="OutsideWarningAcknowledgmentRequired"&&Action==RequestReviewAction.Approve&&!_ackChallenge)
            {
                _ackChallenge=true;_warnings=e.Warnings;Acknowledgment=false;
                OnPropertyChanged(nameof(WarningText));OnPropertyChanged(nameof(HasWarnings));OnPropertyChanged(nameof(NeedsAcknowledgment));
                Error="Có cảnh báo mới từ máy chủ. Hãy xem và xác nhận trước khi tiếp tục.";
            }
            else
            {
                _requiresReload=e.OutcomeUnknown||e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden||e.Code=="OutsideWarningAcknowledgmentRequired";
                if(_requiresReload)_coordinator.RequireRefresh(Target.Id);
                if(e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)_coordinator.Deny(Target.Id);
                Error=e.OutcomeUnknown?"Chưa xác định được kết quả. Đóng hộp thoại và Làm mới để đối chiếu trạng thái; không gửi lại lúc này.":
                    e.StatusCode==HttpStatusCode.NotFound?"Yêu cầu không còn truy cập được. Đóng hộp thoại và Làm mới danh sách.":
                    e.StatusCode==HttpStatusCode.Conflict?"Yêu cầu đã thay đổi. Lý do được giữ ở đây; đóng hộp thoại và Làm mới trước quyết định tiếp.":e.Message;
                if(e.ValidationErrors?.Count>0)Error=string.Join("\n",e.ValidationErrors.Values.SelectMany(v=>v))+(_requiresReload?"\nĐóng hộp thoại và Làm mới trước khi tiếp tục.":"");
            }
        }
        catch(Exception){_requiresReload=true;_coordinator.RequireRefresh(Target.Id);Error="Chưa nhận được kết quả chắc chắn. Đóng hộp thoại và Làm mới để đối chiếu trước khi thao tác tiếp.";}
        finally{IsBusy=false;}
    }
}
