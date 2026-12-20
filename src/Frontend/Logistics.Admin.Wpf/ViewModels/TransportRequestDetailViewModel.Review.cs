using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Requests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestDetailViewModel
{
    public RequestReviewCoordinator? Review {get;}
    private bool _attached,_dataCurrent;
    private long _readRevision;
    public bool CanReview=>!IsBusy&&_dataCurrent&&Detail?.Request.Status=="PendingReview"&&Review?.CanAct(Detail.Request.Id)==true;
    public string DecisionText=>Detail?.Request.Status switch
    {
        "Rejected"=>"Từ chối: "+(Detail.Request.RejectedAt.HasValue?FormatTime(Detail.Request.RejectedAt):"Chưa có thời gian được ghi nhận")+"\nLý do: "+(Detail.Request.RejectionReason??"Chưa có lý do được ghi nhận"),
        _ when Detail?.Request.ApprovedAt is not null=>"Đã duyệt lúc "+FormatTime(Detail.Request.ApprovedAt),
        "Approved"=>"Đã duyệt · Chưa có thời gian duyệt được ghi nhận",
        _=>""
    };
    private void NotifyReviewState()=>OnPropertyChanged(nameof(CanReview));
    public void AttachReview(){if(_attached||Review is null)return;_attached=true;Review.StateChanged+=NotifyReviewState;Review.Committed+=OnCommitted;}
    public void DetachReview(){if(!_attached||Review is null)return;_attached=false;Review.StateChanged-=NotifyReviewState;Review.Committed-=OnCommitted;}
    private void OnCommitted(RequestReviewChange change)
    {
        if(_requestId!=change.Id)return;
        ++_readRevision;IsBusy=false;
        if(change.Deleted){_dataCurrent=false;StatusMessage="Yêu cầu không còn trong danh sách đang hoạt động.";}
        else if(change.Detail is not null){Detail=change.Detail;_dataCurrent=true;StatusMessage=change.Message;}
        NotifyReviewState();
    }
    public Task ReviewAsync(RequestReviewAction action,Window owner)
    {
        if(!CanReview||Detail is null||Review is null)return Task.CompletedTask;
        var row=Detail.Request;
        return RequestReviewDialog.OpenAsync(owner,Review,new(row.Id,row.RequestCode,row.RowVersion,row.Status,row.RequestType,row.IsFastTrack),action);
    }
}
