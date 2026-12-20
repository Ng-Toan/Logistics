using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services;

public enum RequestReviewAction { Approve, Reject, DeleteDraft }
public sealed record RequestReviewTarget(long Id,string Code,long Version,string Status,string RequestType,bool IsFastTrack=false);
public sealed record RequestReviewChange(long Id,TransportRequestDetailResponse? Detail,bool Deleted,string Message);

// UI-thread scoped notifications; singleton across list/detail, never touches an editor.
public sealed class RequestReviewCoordinator(ITransportRequestApiClient api,IAuthenticationSession session)
{
    private readonly HashSet<long> _busy=[];
    private readonly HashSet<long> _blocked=[];
    private readonly HashSet<long> _denied=[];
    private readonly Dictionary<long,string> _reasonDrafts=[];
    public string ReasonDraft(long id)=>_reasonDrafts.GetValueOrDefault(id,"");
    public void RememberReason(long id,string reason)=>_reasonDrafts[id]=reason;
    public long Revision {get;private set;}
    public event Action? StateChanged;
    public event Action<RequestReviewChange>? Committed;
    public bool IsAdmin => session.IsAuthenticated && string.Equals(session.Role,"Admin",StringComparison.OrdinalIgnoreCase);
    public bool CanAct(long id) => IsAdmin && !_busy.Contains(id) && !_blocked.Contains(id) && !_denied.Contains(id);
    public bool TryBegin(long id)
    {
        if(!CanAct(id))return false;
        _busy.Add(id);StateChanged?.Invoke();return true;
    }
    public void End(long id){_busy.Remove(id);StateChanged?.Invoke();}
    public void RequireRefresh(long id){_blocked.Add(id);Revision++;StateChanged?.Invoke();}
    public void Deny(long id){_denied.Add(id);RequireRefresh(id);}
    public void ReadSucceeded(long id,long? revision=null)
    {
        if(!IsAdmin||revision.HasValue&&revision!=Revision)return;
        // A new successful protected read also establishes access after reauthentication.
        var changed=_blocked.Remove(id)|_denied.Remove(id);
        if(changed)StateChanged?.Invoke();
    }
    public async Task<TransportRequestDetailResponse> ReadAsync(long id)
    {var revision=Revision;var detail=await api.GetByIdAsync(id);ReadSucceeded(id,revision);return detail;}
    public Task<FastTrackPricingPreviewResponse> PreviewFastTrackPricingAsync(long id, long? vehicleTypeId, CancellationToken ct = default)
        => api.GetFastTrackPricingPreviewAsync(id, vehicleTypeId, ct);

    public async Task ExecuteAsync(RequestReviewTarget target,RequestReviewAction action,string reason,bool acknowledgment,string? routePricingReceipt=null)
    {
        TransportRequestDetailResponse? detail=null;bool deleted=action==RequestReviewAction.DeleteDraft;
        switch(action)
        {
            case RequestReviewAction.Approve:
                detail=await api.ApproveAsync(target.Id,new()
                {
                    RowVersion=target.Version,
                    AcknowledgeOutsideWarning=acknowledgment,
                    RoutePricingReceipt=routePricingReceipt
                });
                break;
            case RequestReviewAction.Reject: detail=await api.RejectAsync(target.Id,new(){RowVersion=target.Version,Reason=reason});break;
            case RequestReviewAction.DeleteDraft: await api.DeleteDraftAsync(target.Id,target.Version);break;
        }
        _reasonDrafts.Remove(target.Id);
        // Subscribers project the committed response before attempting any refresh.
        Committed?.Invoke(new(target.Id,detail,deleted,deleted?"Đã xóa nháp khỏi danh sách.":"Đã xử lý yêu cầu thành công."));
    }
}
