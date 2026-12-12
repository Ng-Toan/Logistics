using System.Net;
using System.ComponentModel.DataAnnotations;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class RequestReviewUiTests
{
    private sealed class Session(string role="Admin") : IAuthenticationSession
    {
        public long? AccountId=>1;public string? Username=>"synthetic";public string? Role=>role;public string? AccessToken=>"synthetic";public DateTimeOffset? AccessTokenExpiresAt=>null;public string? RefreshToken=>null;public DateTimeOffset? RefreshTokenExpiresAt=>null;public bool IsAuthenticated=>true;
        public void Set(LoginResponse r){}public void Update(CurrentUserResponse r){}public void Clear(){}
    }
    internal static TransportRequestDetailResponse Detail(long id=71,string status="PendingReview",long version=8)=>new(
        new(id,"REQ-MẪU-"+id,1,"Doanh nghiệp tổng hợp kiểm thử",status,"Manual","Normal",750,3,2,1,2,version,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow),"synthetic@example.invalid",true,true,null,"InArea",null,null,null,
        [new(1,null,"Pickup",1,"Kho mẫu A","0901234567","Địa chỉ tổng hợp kiểm thử, kho A, khu tiếp nhận hàng hóa mẫu",10.77m,106.69m,null,null,"Liên hệ trước khi đến kho mẫu.",DateTimeOffset.UtcNow),
         new(2,null,"Pickup",2,"Kho mẫu B","0901234567","Địa chỉ tổng hợp kiểm thử, kho B, khu tiếp nhận hàng hóa mẫu",10.77m,106.69m,null,null,null,DateTimeOffset.UtcNow),
         new(3,null,"Delivery",3,"Điểm nhận mẫu","0901234567","Địa chỉ giao tổng hợp kiểm thử, không phải địa điểm thật",10.77m,106.69m,null,null,null,DateTimeOffset.UtcNow)],
        [new(1,"LOT-MẪU-1","Gạo",1,3,10,"bao",250,0.5m,null,"Giữ khô ráo."),new(2,"LOT-MẪU-2","Trái cây",2,3,50,"thùng",500,2.5m,null,"Hàng dễ dập.")]);
    private sealed class Api : ITransportRequestApiClient
    {
        public int Calls;public long LastId,LastVersion;public Exception? Failure;public TransportRequestDetailResponse Current=Detail();
        public Func<TransportRequestListQuery,Task<TransportRequestPageResponse>>? Page;
        public int Reads;
        public Func<long,CancellationToken,Task<TransportRequestDetailResponse>>? Read;
        public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery q,CancellationToken t=default)=>Page?.Invoke(q)??Task.FromResult(new TransportRequestPageResponse([Current.Request],1,q.Page,25));
        public Task<TransportRequestDetailResponse> GetByIdAsync(long id,CancellationToken t=default){Reads++;return Read?.Invoke(id,t)??Task.FromResult(Current);}
        public Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(CancellationToken t=default)=>Task.FromResult<IReadOnlyList<TransportRequestSummaryResponse>>([Current.Request]);
        public Task<TransportRequestDetailResponse> CreateDraftAsync(CreateTransportRequestDraftRequest r,CancellationToken t=default)=>throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> UpdateDraftAsync(long id,UpdateTransportRequestDraftRequest r,CancellationToken t=default)=>throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> SubmitAsync(long id,SubmitTransportRequestRequest r,CancellationToken t=default)=>throw new NotSupportedException();
        public Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest r,CancellationToken t=default)=>throw new NotSupportedException();
        private void Write(long id,long? version){Calls++;LastId=id;LastVersion=version!.Value;if(Failure is not null)throw Failure;}
        public Task<TransportRequestDetailResponse> ApproveAsync(long id,ApproveTransportRequestRequest r,CancellationToken t=default){Write(id,r.RowVersion);return Task.FromResult(Current=Detail(id,"Approved",9));}
        public Task<TransportRequestDetailResponse> RejectAsync(long id,RejectTransportRequestRequest r,CancellationToken t=default){Write(id,r.RowVersion);return Task.FromResult(Current=Detail(id,"Rejected",9) with{Request=Detail(id,"Rejected",9).Request with{RejectionReason=r.Reason,RejectedAt=DateTimeOffset.UtcNow}});}
        public Task<TransportRequestSoftDeleteResponse> DeleteDraftAsync(long id,long v,CancellationToken t=default){Write(id,v);return Task.FromResult(new TransportRequestSoftDeleteResponse(id,"SYNTHETIC",DateTimeOffset.UtcNow,9));}
    }
    private static void Sta(Func<Task> action)
    {
        Exception? error=null;var thread=new Thread(()=>{var d=Dispatcher.CurrentDispatcher;d.InvokeAsync(async()=>{try{await action();}catch(Exception e){error=e;}finally{d.BeginInvokeShutdown(DispatcherPriority.Background);}});Dispatcher.Run();});thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(90)));if(error is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    [Theory][InlineData(" ")][InlineData("\u00a0\n")][InlineData("valid")][InlineData("1234567890")][InlineData("Lý do hợp lệ")]
    public void ReasonValidationAndUtf16Limits(string reason)=>Sta(async()=>
    {
        var api=new Api();var coordinator=new RequestReviewCoordinator(api,new Session());var vm=new RequestReviewDialogViewModel(coordinator,new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Reject){Reason=reason};
        var input = new RejectTransportRequestRequest { Reason = reason };
        var errors = new List<ValidationResult>();
        var valid = Validator.TryValidateProperty(input.Reason, new ValidationContext(input) { MemberName = nameof(input.Reason) }, errors);
        Assert.Equal(valid, vm.CanConfirm); Assert.Equal(valid, vm.ReasonError.Length == 0);
        vm.Reason=string.Concat(Enumerable.Repeat("😀",250));Assert.False(vm.CanConfirm);
        vm.Reason=string.Concat(Enumerable.Repeat("😀",249))+"Áa";Assert.True(vm.CanConfirm);
        Assert.Equal("500/500", vm.ReasonCounter);
        vm.Reason+="x";Assert.False(vm.CanConfirm);await vm.ConfirmAsync();Assert.Equal(0,api.Calls);
    });
    [Theory][InlineData(4,false)][InlineData(5,true)][InlineData(9,true)][InlineData(10,true)][InlineData(500,true)][InlineData(501,false)]
    public void RejectReasonBoundariesKeepUiAndPayloadInSync(int length, bool valid)=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());
        var vm=new RequestReviewDialogViewModel(c,new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Reject)
            {Reason=" \t"+new string('Á',length)+"\n\u00a0"};
        Assert.Equal(valid,vm.CanConfirm);Assert.Equal(valid,vm.ConfirmCommand.CanExecute(null));
        Assert.Equal($"{length}/500",vm.ReasonCounter);
        await vm.ConfirmAsync();Assert.Equal(valid?1:0,api.Calls);
        if(valid)Assert.Equal(new string('Á',length),api.Current.Request.RejectionReason);
        else Assert.NotEmpty(vm.ReasonError);
    });
    [Fact]public void NumericReasonCannotConfirmAndCorrectionReenablesTheButton()=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());
        var vm=new RequestReviewDialogViewModel(c,new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Reject){Reason="1234567890"};
        Assert.False(vm.CanConfirm);Assert.Contains("chữ cái",vm.ReasonError);
        await vm.ConfirmAsync();Assert.Equal(0,api.Calls);
        vm.Reason="Trễ hàng";Assert.True(vm.CanConfirm);Assert.Empty(vm.ReasonError);
        await vm.ConfirmAsync();Assert.Equal(1,api.Calls);
    });
    [Fact]public void ReasonTextStartsNearTopLeftWithoutDoublePadding()=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());
        var vm=new RequestReviewDialogViewModel(c,new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Reject){Reason="Trễ hàng"};
        var dialog=new RequestReviewDialog(vm){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            dialog.Show();await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);dialog.UpdateLayout();
            var input=(System.Windows.Controls.TextBox)dialog.FindName("ReasonInput");
            var first=input.GetRectFromCharacterIndex(0);
            Assert.False(first.IsEmpty);Assert.InRange(first.Left,7,12);Assert.InRange(first.Top,5,12);
            Assert.Equal(VerticalAlignment.Top,input.VerticalContentAlignment);
            Assert.True(vm.CanConfirm);Assert.Equal(0,api.Calls);
        }
        finally{dialog.Close();}
    });
    [Theory][InlineData(400)][InlineData(401)][InlineData(403)][InlineData(404)][InlineData(409)][InlineData(503)]
    public void FailedActionKeepsReasonAndLocksUncertainOrStale(int status)=>Sta(async()=>
    {
        var api=new Api {Failure=new AuthenticationApiException("Thông báo an toàn",(HttpStatusCode)status){OutcomeUnknown=status==503}};var c=new RequestReviewCoordinator(api,new Session());var vm=new RequestReviewDialogViewModel(c,new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Reject){Reason=" Lý do đang nhập "};
        Assert.True(c.TryBegin(71));Assert.False(c.TryBegin(71));await vm.ConfirmAsync();Assert.Equal(" Lý do đang nhập ",vm.Reason);Assert.NotEmpty(vm.Error);c.End(71);
        Assert.Equal(status==400,c.CanAct(71));if(status!=400){c.ReadSucceeded(71);Assert.True(c.CanAct(71));}Assert.Equal(1,api.Calls);
        var reopened=new RequestReviewDialogViewModel(c,vm.Target,RequestReviewAction.Reject);Assert.Equal(vm.Reason,reopened.Reason);
    });
    [Fact] public void NewOutsideWarningRequiresNewUserConfirmationAndSameVersion()=>Sta(async()=>
    {
        var api=new Api{Failure=new AuthenticationApiException("warning",HttpStatusCode.BadRequest){Code="OutsideWarningAcknowledgmentRequired",Warnings=[new("OutsideServiceArea","Điểm ngoài vùng mới",[11])]}};var c=new RequestReviewCoordinator(api,new Session());var vm=new RequestReviewDialogViewModel(c,new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Approve);
        await vm.ConfirmAsync();Assert.False(vm.CanConfirm);Assert.True(vm.NeedsAcknowledgment);api.Failure=null;vm.Acknowledgment=true;await vm.ConfirmAsync();Assert.Equal(2,api.Calls);Assert.Equal(8,api.LastVersion);Assert.Equal(71,api.LastId);
    });
    [Fact]public void SelectionChangedStillUsesCapturedIdAndSharedBusyGuard()=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());var list=new TransportRequestListViewModel(api,c);list.AttachReview();await list.LoadAsync();list.SelectedRequest=list.RequestItems[0];Assert.True(list.CanReview);
        var target=new RequestReviewTarget(71,"REQ71",8,"PendingReview","Normal");Assert.True(c.TryBegin(71));Assert.False(list.CanReview);Assert.False(c.TryBegin(71));list.SelectedRequest=new(Detail(72).Request);
        var vm=new RequestReviewDialogViewModel(c,target,RequestReviewAction.Reject){Reason="Lý do kiểm thử"};await vm.ConfirmAsync();Assert.Equal(71,api.LastId);c.End(71);list.DetachReview();
        Assert.False(new RequestReviewCoordinator(api,new Session("Driver")).CanAct(71));
    });
    [Fact]public void CommittedResponseSurvivesRefreshFailureAndDetailSynchronizes()=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());var list=new TransportRequestListViewModel(api,c);var detail=new TransportRequestDetailViewModel(api,c);list.AttachReview();detail.AttachReview();await list.LoadAsync();list.SelectedRequest=list.RequestItems[0];await detail.LoadAsync(71);
        api.Page=_=>throw new AuthenticationApiException("offline");await c.ExecuteAsync(new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Approve,"",false);
        Assert.Equal("Approved",list.RequestItems[0].Status);Assert.Equal("Approved",detail.Detail!.Request.Status);Assert.Contains("thành công",list.StatusMessage);Assert.False(list.CanReview);list.DetachReview();detail.DetachReview();
    });
    [Fact]public void OldPageCannotOverwriteNewerCommittedResponse()=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());var list=new TransportRequestListViewModel(api,c);list.AttachReview();await list.LoadAsync();var old=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=_=>old.Task;var loading=list.LoadAsync();
        api.Page=q=>Task.FromResult(new TransportRequestPageResponse([Detail(71,"Approved",9).Request],1,1,25));await c.ExecuteAsync(new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Approve,"",false);old.SetResult(new([Detail().Request],1,1,25));await loading;
        Assert.Equal("Approved",list.RequestItems[0].Status);list.DetachReview();
    });
    [Fact]public void ClosedOwnerDoesNotOpenDialogOrSendActionAndReleasesGuard()=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());var owner=new Window();owner.Show();owner.Close();
        await RequestReviewDialog.OpenAsync(owner,c,new(71,"REQ71",8,"PendingReview","Normal"),RequestReviewAction.Approve);
        Assert.Equal(0,api.Calls);Assert.True(c.CanAct(71));
    });
    [Fact]public void ReadStartedBeforeUnknownOutcomeCannotUnlockWrites()=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());var list=new TransportRequestListViewModel(api,c);await list.LoadAsync();list.SelectedRequest=list.RequestItems[0];var pending=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=_=>pending.Task;var loading=list.LoadAsync();
        c.RequireRefresh(71);pending.SetResult(new([api.Current.Request],1,1,25));await loading;Assert.False(c.CanAct(71));api.Page=null;await list.LoadAsync();Assert.True(c.CanAct(71));
    });
    [Fact]public void LastPageFallsBackAndDraftDeleteIsIndependentOfEditor()=>Sta(async()=>
    {
        var api=new Api{Current=Detail() with{Request=Detail().Request with{Status="Draft",SourceType="Excel",RequestType="Redelivery"}}};api.Page=q=>Task.FromResult(new TransportRequestPageResponse([api.Current.Request],26,1,25));var list=new TransportRequestListViewModel(api,new(api,new Session()));await list.LoadAsync();list.SelectedRequest=list.RequestItems[0];Assert.True(list.CanDeleteDraft);Assert.False(list.SelectedRequest.CanEditDraft);
        api.Page=q=>Task.FromResult(q.Page==2?new TransportRequestPageResponse([],25,2,25):new([api.Current.Request],26,1,25));list.NextPageCommand.Execute(null);
        Assert.Contains("Trang 1",list.PageText);
    });
    private static void Capture(Window window,string name)
    {
        window.UpdateLayout();window.Dispatcher.Invoke(DispatcherPriority.ContextIdle,new Action(()=>{}));
        var root=(FrameworkElement)window.Content;var dir=Environment.GetEnvironmentVariable("LOGISTICS_REVIEW_RENDER_DIR");if(string.IsNullOrWhiteSpace(dir))return;System.IO.Directory.CreateDirectory(dir);
        var image=new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth),(int)Math.Ceiling(root.ActualHeight),96,96,PixelFormats.Pbgra32);
        // Normalize the root's layout offset (e.g. Grid.Margin=24) so captures do not crop its right/bottom edges.
        var visual=new DrawingVisual();using(var dc=visual.RenderOpen()){dc.DrawRectangle(window.Background??Brushes.White,null,new Rect(root.RenderSize));dc.DrawRectangle(new VisualBrush(root){Stretch=Stretch.Fill},null,new Rect(root.RenderSize));}image.Render(visual);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var file=System.IO.File.Create(System.IO.Path.Combine(dir,name+".png"));encoder.Save(file);
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir,name+".json"),System.Text.Json.JsonSerializer.Serialize(new{window.Width,window.Height,ActualWidth=root.ActualWidth,ActualHeight=root.ActualHeight,State=window.WindowState.ToString(),Dpi=VisualTreeHelper.GetDpi(window).PixelsPerDip,Scope="Shown production WPF window with synthetic API fixture; WPF visual capture, not desktop screenshot"}));
    }
    [Fact]public void ProductionWindows_RenderSmallNormalAndActualMaximizeWithSafeFooters()=>Sta(async()=>
    {
        var api=new Api();var c=new RequestReviewCoordinator(api,new Session());
        foreach(var size in new[]{(1000,700),(1280,800),(0,0)})
        {
            var mode=size.Item1==0?"maximize":$"{size.Item1}x{size.Item2}";
            var listVm=new TransportRequestListViewModel(api,c);var list=new Window{Content=new RequestView(listVm),Width=1000,Height=700,ShowInTaskbar=false};list.Show();if(size.Item1==0)list.WindowState=WindowState.Maximized;else{list.Width=size.Item1;list.Height=size.Item2;}list.UpdateLayout();await listVm.LoadAsync();listVm.SelectedRequest=listVm.RequestItems[0];Capture(list,"list-"+mode);
            if(size.Item1==1000)api.Current=Detail(71,"Rejected",9) with{Request=Detail(71,"Rejected",9).Request with{RejectedAt=DateTimeOffset.UtcNow,RejectionReason=string.Join(" ",Enumerable.Repeat("Lý do tổng hợp dài để kiểm tra xuống dòng và vùng cuộn.",12))}};
            var detailVm=new TransportRequestDetailViewModel(api,c);var detail=new TransportRequestDetailWindow(71,detailVm){Owner=list,ShowInTaskbar=false};detail.Show();if(size.Item1==0)detail.WindowState=WindowState.Maximized;else{detail.Width=size.Item1;detail.Height=size.Item2;}await detailVm.LoadAsync(71);Capture(detail,"detail-"+mode);
            foreach(var name in new[]{"ApproveRequest","RejectRequest"}){var button=(FrameworkElement)detail.FindName(name);var bounds=button.TransformToAncestor((Visual)detail.Content).TransformBounds(new Rect(button.RenderSize));Assert.InRange(bounds.Bottom,0,((FrameworkElement)detail.Content).ActualHeight);Assert.InRange(bounds.Right,0,((FrameworkElement)detail.Content).ActualWidth);Assert.True(button.ActualHeight>=38);}
            detail.Close();list.Close();api.Current=Detail();
        }
        api.Page=q=>Task.FromResult(new TransportRequestPageResponse([],0,1,25));var emptyVm=new TransportRequestListViewModel(api,c);var empty=new Window{Content=new RequestView(emptyVm),Width=1000,Height=700,Background=new SolidColorBrush(Color.FromRgb(245,247,251)),ShowInTaskbar=false};empty.Show();await emptyVm.LoadAsync();Capture(empty,"list-empty-1000x700");empty.Close();
        foreach(var action in new[]{RequestReviewAction.Reject,RequestReviewAction.Approve,RequestReviewAction.DeleteDraft})
        {
            var vm=new RequestReviewDialogViewModel(c,new(71,"REQ-MẪU-71",8,"PendingReview","Normal"),action,[new("RequestedTimeElapsed","Thời gian mong muốn đã qua. Hãy xem xét khả năng thực hiện trước khi chấp nhận yêu cầu.",[]),new("OutsideServiceArea","Có điểm ngoài vùng phục vụ. "+new string('a',180),[1])]){Reason=string.Join(" ",Enumerable.Repeat("Lý do tổng hợp dài để kiểm tra xuống dòng.",9))};
            var dialog=new RequestReviewDialog(vm){ShowInTaskbar=false};dialog.Show();Capture(dialog,"dialog-"+action);var button=(FrameworkElement)dialog.FindName("ConfirmAction");Assert.True(button.ActualHeight>=38);dialog.Close();Assert.Equal(0,api.Calls);
        }
    });
}
