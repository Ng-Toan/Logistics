using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Requests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestListViewModel
{
    public RequestReviewCoordinator? Review {get;}
    public Visibility AdminVisibility => Review is { IsAdmin: false } ? Visibility.Collapsed : Visibility.Visible;
    private long _loadRevision;
    private bool _dataCurrent,_attached;
    public bool CanReview=>!IsBusy&&_dataCurrent&&!_filtersPending&&SelectedRequest?.Status=="PendingReview"&&Review?.CanAct(SelectedRequest.Id)==true;
    public bool CanDeleteDraft=>!IsBusy&&_dataCurrent&&!_filtersPending&&SelectedRequest?.Status=="Draft"&&Review?.CanAct(SelectedRequest.Id)==true;
    private void NotifyReviewState(){OnPropertyChanged(nameof(CanReview));OnPropertyChanged(nameof(CanDeleteDraft));}
    public void AttachReview()
    {if(_attached||Review is null)return;_attached=true;Review.StateChanged+=NotifyReviewState;Review.Committed+=OnReviewCommitted;}
    public void DetachReview()
    {if(!_attached||Review is null)return;_attached=false;Review.StateChanged-=NotifyReviewState;Review.Committed-=OnReviewCommitted;}
    private async void OnReviewCommitted(RequestReviewChange change)
    {
        ++_loadRevision;IsBusy=false;
        var row=RequestItems.FirstOrDefault(r=>r.Id==change.Id);
        if(row is not null)
        {
            var index=RequestItems.IndexOf(row);bool selected=SelectedRequest?.Id==change.Id;
            if(change.Deleted)RequestItems.RemoveAt(index);
            else if(change.Detail is not null){var updated=new TransportRequestListItem(change.Detail.Request);RequestItems[index]=updated;if(selected)SelectedRequest=updated;}
        }
        StatusMessage=change.Message;
        await LoadAsync();
        if(!_dataCurrent)StatusMessage=change.Message+" Chưa làm mới được danh sách. Bấm Làm mới để kiểm tra bộ lọc và số lượng.";
    }
    public Task ReviewAsync(RequestReviewAction action,Window owner)
    {
        var row=SelectedRequest;
        if(row is null||Review is null||(action==RequestReviewAction.DeleteDraft?!CanDeleteDraft:!CanReview))return Task.CompletedTask;
        var target=new RequestReviewTarget(row.Id,row.RequestCode,row.RowVersion,row.Status,row.RequestType,row.IsFastTrack);
        return RequestReviewDialog.OpenAsync(owner,Review,target,action);
    }
}
