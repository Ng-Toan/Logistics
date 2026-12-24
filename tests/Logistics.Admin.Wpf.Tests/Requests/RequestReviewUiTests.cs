using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.TransportRequests;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;
using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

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
        var errors = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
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

public sealed partial class RequestReviewUiTests
{
    [Theory][InlineData(false)][InlineData(true)]
    public void Request_opened_from_trip_returns_to_same_trip_without_another_window(bool nested)=>Sta(async()=>
    {
        var trips=new TripWorkflowFixtureApi();
        var progress=new RequestFulfillment{RequestId=71,RequestStatus="IN_PROGRESS",RootRequestId=71,RootRequestCode="REQ-71",RootStatus="IN_PROGRESS",
            Executions=[new(71,"REQ-71","IN_PROGRESS",false,31,"TRIP-31","AwaitingReconciliation","Partial",false,false),new(72,"REQ-72","DRAFT",true,null,null,null,"Unknown",false,false)]};
        var api=new Api{Read=(id,_)=>Task.FromResult(Detail(id) with{Request=Detail(id).Request with{Fulfillment=progress with{RequestId=id}}})};
        var requests=new List<TransportRequestDetailWindow>();var tripCreates=0;
        var trip=Logistics.Admin.Wpf.Views.Trips.TripDetailWindow.OpenOrActivate(31,null,id=>
        {
            tripCreates++;return new Logistics.Admin.Wpf.Views.Trips.TripDetailWindow(trips.Detail(id)){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        });
        TransportRequestDetailWindow Create(long id)
        {
            var window=new TransportRequestDetailWindow(id,new TransportRequestDetailViewModel(api)){Opacity=0,ShowInTaskbar=false,ShowActivated=false};requests.Add(window);return window;
        }
        try
        {
            var request=TransportRequestDetailWindow.OpenOrActivate(71,trip,Create);await request.InitialLoad;await Idle();
            if(nested){request=TransportRequestDetailWindow.OpenOrActivate(72,request,Create);await request.InitialLoad;await Idle();}
            var panel=(FulfillmentPanel)request.FindName("FulfillmentDetails");
            Assert.DoesNotContain(All<Button>(panel),b=>Equals(b.Content,"Mở chuyến TRIP-31"));
            Click(panel,"Quay lại chuyến TRIP-31");await Idle();
            Assert.All(requests,w=>Assert.False(w.IsVisible));Assert.True(trip.IsVisible);Assert.Equal(1,tripCreates);
            Assert.Empty(trip.OwnedWindows.Cast<Window>());
            var reopened=TransportRequestDetailWindow.OpenOrActivate(71,trip,Create);await reopened.InitialLoad;
            Assert.True(reopened.IsVisible);Assert.NotSame(requests[0],reopened);Assert.Equal(1,tripCreates);Assert.Equal(0,api.Calls);
        }
        finally{foreach(var request in requests)request.Close();trip.Close();}
    });

    private static RequestFulfillment NavigationProgress(long current) => new()
    {
        RequestId=current, RequestStatus="DRAFT", RootRequestId=71, RootRequestCode="REQ-ROOT", RootStatus="DRAFT",
        Executions=[new(71,"REQ-ROOT","DRAFT",false,null,null,null,"Unknown",false,false),
            new(72,"REQ-SUPPLEMENT","DRAFT",true,null,null,null,"Unknown",false,false)]
    };

    [Theory][InlineData(71)][InlineData(72)]
    public void FulfillmentSelfLinksBecomeLabelsAndOtherLinksUseWorkspaceStyle(long current)=>Sta(async()=>
    {
        var calls=new List<long>();
        var panel=new FulfillmentPanel{CurrentRequestId=current,Progress=NavigationProgress(current),RequestNavigation=calls.Add};
        var owner=new Window{Content=panel,Width=1100,Height=650,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            owner.Show();await Idle();
            Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Đang xem");
            Assert.Single(All<Button>(panel),b=>Equals(b.Content,"Mở hồ sơ"));
            if(current==71)
            {
                Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Đang xem yêu cầu gốc REQ-ROOT");
                Assert.DoesNotContain(All<Button>(panel),b=>Equals(b.Content,"Mở yêu cầu gốc REQ-ROOT"));
            }
            foreach(var button in All<Button>(panel).Where(b=>b.Content?.ToString()?.StartsWith("Mở ")==true))
            {
                Assert.Same(panel.FindResource("WorkspaceToolbarButton"),button.Style);
                Assert.NotNull(button.Tag);Assert.Equal(38,button.ActualHeight);
                Assert.True(button.ActualWidth<400);Assert.Equal(HorizontalAlignment.Left,button.HorizontalAlignment);
            }
            Click(panel,"Mở hồ sơ");
            Assert.Equal(new[]{current==71?72L:71L},calls);
        }
        finally{owner.Close();}
    });

    [Fact]public void BothRootLinksStayDisabledDuringTheSameReadEvenAfterPanelRefresh()=>Sta(async()=>
    {
        var pending=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var calls=new List<long>();
        var panel=new FulfillmentPanel{CurrentRequestId=72,Progress=NavigationProgress(72),
            RequestNavigationAsync=id=>{calls.Add(id);return pending.Task;}};
        var owner=new Window{Content=panel,Width=1100,Height=650,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            owner.Show();await Idle();
            var links=All<Button>(panel).ToArray();Assert.Equal(2,links.Length);
            links[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.All(links,b=>Assert.False(b.IsEnabled));
            for(var i=0;i<20;i++)foreach(var link in links)link.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.Equal(new[]{71L},calls);
            panel.Progress=NavigationProgress(72) with{Issues=["WarehouseSourceNeedsReview"]};await Idle();
            Assert.All(All<Button>(panel),b=>Assert.False(b.IsEnabled));
            pending.SetResult();await Idle();
            Assert.All(All<Button>(panel),b=>Assert.True(b.IsEnabled));
        }
        finally{pending.TrySetResult();owner.Close();}
    });

    [Fact]public void RepeatedOpenWhileLoadingReusesWindowAndClosingAllowsFreshOpen()=>Sta(async()=>
    {
        var pending=new TaskCompletionSource<TransportRequestDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api=new Api{Read=(_,token)=>pending.Task.WaitAsync(token)};var created=new List<TransportRequestDetailWindow>();
        TransportRequestDetailWindow Create(long id)
        {
            var window=new TransportRequestDetailWindow(id,new TransportRequestDetailViewModel(api))
                {Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            created.Add(window);return window;
        }
        try
        {
            var first=TransportRequestDetailWindow.OpenOrActivate(71,null,Create);await Idle();
            Assert.False(first.InitialLoad.IsCompleted);Assert.Equal(1,api.Reads);
            for(var i=0;i<30;i++)Assert.Same(first,TransportRequestDetailWindow.OpenOrActivate(71,null,Create));
            Assert.Single(created);Assert.Equal(1,api.Reads);
            pending.SetResult(Detail(71));await first.InitialLoad;await Idle();
            first.WindowState=WindowState.Minimized;
            Assert.Same(first,TransportRequestDetailWindow.OpenOrActivate(71,null,Create));
            Assert.NotEqual(WindowState.Minimized,first.WindowState);
            first.Close();
            var reopened=TransportRequestDetailWindow.OpenOrActivate(71,null,Create);await reopened.InitialLoad;
            Assert.NotSame(first,reopened);Assert.Equal(2,created.Count);Assert.Equal(2,api.Reads);
        }
        finally{foreach(var window in created)window.Close();}
    });

    [Fact]public void FailedNavigationUnlocksBothLinksAndAllowsRetry()=>Sta(async()=>
    {
        var calls=0;
        var panel=new FulfillmentPanel{CurrentRequestId=72,Progress=NavigationProgress(72),RequestNavigationAsync=_=>
            {calls++;return Task.FromException(new InvalidOperationException("Synthetic navigation failure"));}};
        var owner=new Window{Content=panel,Width=1100,Height=650,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            owner.Show();await Idle();Click(panel,"Mở yêu cầu gốc REQ-ROOT");await Idle();
            Assert.Equal(1,calls);Assert.All(All<Button>(panel),b=>Assert.True(b.IsEnabled));
            Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Không mở được chi tiết. Vui lòng thử lại.");
            panel.RequestNavigationAsync=_=>{calls++;return Task.CompletedTask;};Click(panel,"Mở hồ sơ");await Idle();
            Assert.Equal(2,calls);Assert.All(All<Button>(panel),b=>Assert.True(b.IsEnabled));
        }
        finally{owner.Close();}
    });

    [Fact]public void LegacyEntryPointsRegisterAndDuplicateLoadedWindowDoesNotReadAgain()=>Sta(async()=>
    {
        var api=new Api();
        var first=new TransportRequestDetailWindow(71,new TransportRequestDetailViewModel(api)){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        var duplicate=new TransportRequestDetailWindow(71,new TransportRequestDetailViewModel(api)){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        var closed=false;duplicate.Closed+=(_,_)=>closed=true;
        try
        {
            first.Show();await first.InitialLoad;
            Assert.Same(first,TransportRequestDetailWindow.OpenOrActivate(71,null,_=>throw new InvalidOperationException("Must reuse the open detail.")));
            duplicate.Show();await Idle();Assert.True(closed);Assert.Equal(1,api.Reads);Assert.True(first.IsLoaded);
            Assert.DoesNotContain(All<Expander>(first),e=>Equals(e.Header,"Nghĩa vụ và các lần thực hiện"));
            Assert.Contains(All<TextBlock>(first),t=>t.Text=="Nghĩa vụ và các lần thực hiện");
        }
        finally{duplicate.Close();first.Close();}
    });

    [Fact]public void ClosingPendingReadCancelsItAndReleasesWindowRegistration()=>Sta(async()=>
    {
        var pending=new TaskCompletionSource<TransportRequestDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken captured=default;
        var api=new Api{Read=(_,token)=>{captured=token;return pending.Task.WaitAsync(token);}};
        var created=new List<TransportRequestDetailWindow>();
        TransportRequestDetailWindow Create(long id)
        {
            var window=new TransportRequestDetailWindow(id,new TransportRequestDetailViewModel(api)){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            created.Add(window);return window;
        }
        try
        {
            var first=TransportRequestDetailWindow.OpenOrActivate(71,null,Create);await Idle();first.Close();
            Assert.True(captured.IsCancellationRequested);await first.InitialLoad;
            api.Read=(id,_)=>Task.FromResult(Detail(id));
            var next=TransportRequestDetailWindow.OpenOrActivate(71,null,Create);await next.InitialLoad;
            Assert.NotSame(first,next);Assert.Equal(2,api.Reads);
            var other=TransportRequestDetailWindow.OpenOrActivate(72,null,Create);await other.InitialLoad;
            Assert.NotSame(next,other);Assert.Equal(3,api.Reads);
        }
        finally{foreach(var window in created)window.Close();}
    });
}

public sealed partial class RequestReviewUiTests
{
    [Fact]
    public void DispatchedRequestUsesOneStatusAndKeepsEvidenceNavigation()=>Sta(async()=>
    {
        var progress=new RequestFulfillment{RequestId=71,RootRequestId=71,RootRequestCode="REQ-71",RootStatus="DISPATCHED",RequestStatus="DISPATCHED",RootDispatched=true};
        var data=Detail(status:"Dispatched");var api=new Api{Current=data with{Request=data.Request with{Fulfillment=progress}}};
        var vm=new TransportRequestListViewModel(api);var view=new RequestView(vm);var owner=new Window{Content=view};
        var detailVm=new TransportRequestDetailViewModel(api);var detail=new TransportRequestDetailWindow(71,detailVm);
        owner.Show();detail.Show();
        try
        {
            await vm.LoadAsync();await detailVm.LoadAsync(71);
            Assert.Contains(vm.StatusOptions,o=>o.Code=="Dispatched"&&o.Label=="Đã điều phối");
            Assert.Equal("Đã điều phối",vm.RequestItems.Single().StatusText);
            Assert.DoesNotContain(All<DataGrid>(view).SelectMany(g=>g.Columns),c=>Equals(c.Header,"Tiến độ hồ sơ gốc"));
            Assert.DoesNotContain(All<TabItem>(detail),t=>Equals(t.Header,"Tiến độ dịch vụ gốc"));
            Assert.DoesNotContain(All<Expander>(detail),e=>Equals(e.Header,"Nghĩa vụ và các lần thực hiện"));
            Assert.Contains(All<TextBlock>(detail),t=>t.Text=="Nghĩa vụ và các lần thực hiện");await Idle();
            var panel=All<FulfillmentPanel>(detail).Single();Assert.False(panel.ShowProgress);
            Capture(owner,"request-dispatched-list");Capture(detail,"request-dispatched-detail");
            Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Đang xem yêu cầu gốc REQ-71");
            Assert.DoesNotContain(All<Button>(panel),b=>Equals(b.Content,"Mở yêu cầu gốc REQ-71"));
            Assert.DoesNotContain(All<TextBlock>(panel),t=>t.Text=="Đã điều phối");
            api.Current=api.Current with{Request=api.Current.Request with{Status="InProgress"}};
            await vm.LoadAsync();await detailVm.LoadAsync(71);Assert.Equal("Đang thực hiện",vm.RequestItems.Single().StatusText);
        }
        finally{detail.Close();owner.Close();}
    });
    [Theory]
    [InlineData(false,false,false,"Chưa thực hiện")]
    [InlineData(false,true,false,"Đã điều phối")]
    [InlineData(false,true,true,"Đã điều phối")]
    [InlineData(true,true,true,"Đang thực hiện")]
    public void ContractExecutionProgressIsIndependentOfWarnings(bool started,bool dispatched,bool warn,string label)
    {
        var p=new RequestFulfillment{RootRequestId=1,RootStarted=started,RootDispatched=dispatched,
            RootStatus=started?"IN_PROGRESS":dispatched?"DISPATCHED":"READY_FOR_DISPATCH",Issues=warn?["OperationalHistoryNeedsReview"]:[]};
        Assert.Equal(label,FulfillmentPresentation.Label(p));
        Assert.Equal(warn,!string.IsNullOrWhiteSpace(FulfillmentPresentation.Warning(p)));
        Assert.False(p.CanAssessFinalCollection);
    }
    [Fact]
    public void ProvenTransportCompletionWithOldStoredStatusWaitsForUpgradeBeforeOfficialCompletion()
    {
        var p=new RequestFulfillment{RootRequestId=1,RootStatus="IN_PROGRESS",RootStarted=true,RootObligationsComplete=true,RootTripsCompleted=true,CurrentContractActive=true};
        Assert.Equal("Chưa xác định được tiến độ",FulfillmentPresentation.Label(p));
        Assert.Contains("Trạng thái lịch sử",FulfillmentPresentation.Warning(p));
        Assert.False(p.CanAssessFinalCollection); // Stored root must be reconciled before payment.
        var upgraded=p with{RootStatus="COMPLETED"};Assert.Equal("Đã hoàn thành vận chuyển",FulfillmentPresentation.Label(upgraded));
        Assert.Empty(FulfillmentPresentation.Warning(upgraded));Assert.True(upgraded.CanAssessFinalCollection);
    }
    [Theory]
    [InlineData("IN_PROGRESS")][InlineData("COMPLETED")]
    public void MissingStartEvidenceDoesNotInventHistoricalProgress(string status)
    {
        var p=new RequestFulfillment{RootRequestId=1,RootStatus=status};
        Assert.Equal("Chưa xác định được tiến độ",FulfillmentPresentation.Label(p));
        Assert.NotEmpty(FulfillmentPresentation.Warning(p));Assert.False(p.CanAssessFinalCollection);
    }
}

public sealed partial class RequestReviewUiTests
{
    [Fact]
    public void RootScopeSurvivesPaginationAndFallbackToLastRemainingPage()=>Sta(async()=>
    {
        var queries=new List<TransportRequestListQuery>();var shrink=false;
        var api=new Api{Page=q=>{queries.Add(q);return Task.FromResult(new TransportRequestPageResponse(q.Page>1?[]:[Detail().Request],shrink?1:60,q.Page,25));}};
        var vm=new TransportRequestListViewModel(api){SearchText="sticky"};await vm.LoadAsync();shrink=true;
        vm.NextPageCommand.Execute(null);await FilterFinished(vm);
        Assert.Equal(new[]{1,2,1},queries.Select(q=>q.Page));Assert.All(queries,q=>{Assert.Equal("Roots",q.Scope);Assert.Equal("sticky",q.Search);});
        Assert.Contains("Trang 1",vm.PageText);Assert.Contains("Tổng 1",vm.PageText);
    });

    [Theory]
    [InlineData("")] [InlineData("   ")] [InlineData("\t")]
    public void EmptyOrWhitespaceDisablesSearchButRefreshStillAppliesClearedKeyword(string blank) => Sta(async () =>
    {
        var queries = new List<TransportRequestListQuery>();
        var api = new Api { Page = q => { queries.Add(q); return Task.FromResult(new TransportRequestPageResponse([], 0, 1, 25)); } };
        var vm = new TransportRequestListViewModel(api);
        await vm.LoadAsync();
        var changes = 0; vm.SearchCommand.CanExecuteChanged += (_, _) => changes++;
        vm.SearchText = "REQ000001"; Assert.True(vm.SearchCommand.CanExecute(null));
        vm.SearchText = blank; Assert.False(vm.SearchCommand.CanExecute(null)); Assert.True(changes > 0);
        var before = queries.Count; vm.SearchCommand.Execute(null); Assert.Equal(before, queries.Count);
        Assert.True(vm.RefreshCommand.CanExecute(null)); vm.RefreshCommand.Execute(null); await FilterFinished(vm);
        Assert.Equal(before + 1, queries.Count); Assert.Equal(blank, queries[^1].Search);
    });

    [Fact]
    public void SelectedRequestHasCustomerSelectionColorAfterFocusMovesToToolbar() => Sta(async () =>
    {
        var vm = new TransportRequestListViewModel(new Api()); var view = new RequestView(vm);
        var window = new Window { Content = view, Width = 1000, Height = 700, ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show(); await FilterFinished(vm); window.UpdateLayout();
            var search = (Button)view.FindName("SearchRequestsButton"); Assert.False(search.IsEnabled);
            ((TextBox)view.FindName("RequestSearchBox")).Text = "REQ";
            await Dispatcher.Yield(DispatcherPriority.DataBind); Assert.True(search.IsEnabled);
            var grid = (DataGrid)view.FindName("RequestGrid"); grid.SelectedItem = vm.RequestItems[0];
            window.UpdateLayout();
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            Assert.True(row.IsSelected);
            var expected = Color.FromRgb(191, 219, 254);
            Assert.Equal(expected, ((SolidColorBrush)row.Background).Color);
            Keyboard.Focus((Button)view.FindName("CreateRequestButton")); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(expected, ((SolidColorBrush)row.Background).Color);
            Assert.Same(vm.RequestItems[0], vm.SelectedRequest);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void SearchButtonAndEnterApplyLatestTextToPageOneWithCurrentStatus(bool enter) => Sta(async () =>
    {
        var queries = new List<TransportRequestListQuery>();
        var api = new Api { Page = q =>
        {
            queries.Add(q);
            return Task.FromResult(new TransportRequestPageResponse([Detail(71, q.Status ?? "Approved").Request], 60, q.Page, 25));
        }};
        var vm = new TransportRequestListViewModel(api);
        var view = new RequestView(vm);
        var window = new Window { Content = view, Width = 1000, Height = 700, ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show(); await FilterFinished(vm);
            ((ComboBox)view.FindName("RequestStatusFilter")).SelectedItem = vm.StatusOptions.Single(s => s.Code == "Approved");
            await FilterFinished(vm);
            vm.NextPageCommand.Execute(null); await FilterFinished(vm); Assert.Contains("Trang 2", vm.PageText);
            var search = (TextBox)view.FindName("RequestSearchBox"); search.Text = "  req-mẫu-71  ";
            var readsBefore = queries.Count;
            if (enter)
            {
                var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(search), 0, Key.Enter)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                search.RaiseEvent(key); Assert.True(key.Handled);
            }
            else
            {
                var button = (Button)view.FindName("SearchRequestsButton");
                Assert.Same(vm.SearchCommand, button.Command); Assert.True(button.Command.CanExecute(null));
                button.Command.Execute(null);
            }
            await FilterFinished(vm);
            Assert.Equal(readsBefore + 1, queries.Count);
            Assert.Equal("  req-mẫu-71  ", queries[^1].Search);
            Assert.Equal("Approved", queries[^1].Status); Assert.Equal(1, queries[^1].Page);
            Assert.False(vm.ShowEmptyState);
            var beforeClear = queries.Count;
            search.Clear();
            await FilterFinished(vm);
            Assert.Equal(beforeClear + 1, queries.Count);
            Assert.Equal("", queries[^1].Search);
            Assert.Equal("Approved", queries[^1].Status);
            Assert.Equal(1, queries[^1].Page);
            search.Text = " ";
            await FilterFinished(vm);
            Assert.Equal(beforeClear + 1, queries.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void LoadingEmptyAndFailedReadsHaveDistinctFeedbackAndKeepFiltersUsable() => Sta(async () =>
    {
        var response = new TaskCompletionSource<TransportRequestPageResponse>();
        var api = new Api { Page = _ => response.Task };
        var vm = new TransportRequestListViewModel(api);
        var view = new RequestView(vm);
        var window = new Window { Content = view, Width = 1000, Height = 700, ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show(); window.UpdateLayout();
            var loading = (FrameworkElement)view.FindName("RequestLoadingIndicator");
            var empty = (TextBlock)view.FindName("RequestEmptyState");
            Assert.True(vm.IsBusy); Assert.False(vm.ShowEmptyState);
            Assert.Equal(Visibility.Visible, loading.Visibility); Assert.Equal(Visibility.Collapsed, empty.Visibility);
            Assert.False(vm.SearchCommand.CanExecute(null));
            Assert.True(((ComboBox)view.FindName("RequestStatusFilter")).IsEnabled);
            response.SetResult(new([], 0, 1, 25)); await FilterFinished(vm); window.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, loading.Visibility); Assert.Equal(Visibility.Visible, empty.Visibility);
            Assert.Equal("Chưa có yêu cầu vận chuyển.", empty.Text);

            vm.SearchText = "không tìm thấy"; Assert.False(vm.ShowEmptyState);
            api.Page = _ => Task.FromResult(new TransportRequestPageResponse([], 0, 1, 25));
            await vm.SearchAsync(); window.UpdateLayout();
            Assert.True(vm.ShowEmptyState); Assert.Contains("Không có yêu cầu phù hợp", empty.Text);
            api.Page = _ => throw new AuthenticationApiException("Lỗi đọc dữ liệu giả lập", HttpStatusCode.ServiceUnavailable);
            await vm.LoadAsync(); window.UpdateLayout();
            Assert.False(vm.ShowEmptyState); Assert.Equal(Visibility.Collapsed, empty.Visibility);
            Assert.Contains("Không tải được danh sách", vm.StatusMessage);
        }
        finally { window.Close(); }
    });
    private static async Task FilterFinished(TransportRequestListViewModel vm)
    {
        var until=DateTime.UtcNow.AddSeconds(5);
        while(vm.IsBusy&&DateTime.UtcNow<until)await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(vm.IsBusy);
    }
    [Fact]public void SelectingStatusAutomaticallyQueriesPageOneAndKeepsSearch()=>Sta(async()=>
    {
        var queries=new List<TransportRequestListQuery>();
        var api=new Api{Page=q=>{queries.Add(q);return Task.FromResult(new TransportRequestPageResponse([Detail(71,q.Status??"Approved").Request],60,q.Page,25));}};
        var vm=new TransportRequestListViewModel(api);Assert.Empty(queries);await vm.LoadAsync();vm.NextPageCommand.Execute(null);await FilterFinished(vm);Assert.Contains("Trang 2",vm.PageText);
        vm.SearchText="A&B mã mẫu";vm.SelectedStatus=vm.StatusOptions.Single(s=>s.Code=="Cancelled");await FilterFinished(vm);
        Assert.Equal("Cancelled",queries[^1].Status);Assert.Equal(1,queries[^1].Page);Assert.Equal("A&B mã mẫu",queries[^1].Search);Assert.Equal("Cancelled",vm.RequestItems.Single().Status);Assert.Contains("Trang 1",vm.PageText);
        vm.SelectedStatus=vm.StatusOptions[0];await FilterFinished(vm);Assert.Null(queries[^1].Status);Assert.Equal("A&B mã mẫu",queries[^1].Search);
    });
    [Theory][InlineData(false)][InlineData(true)]
    public void OldPageResultOrErrorCannotOverwriteNewStatus(bool oldFails)=>Sta(async()=>
    {
        var api=new Api();var vm=new TransportRequestListViewModel(api);await vm.LoadAsync();
        var old=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=_=>old.Task;var oldLoad=vm.LoadAsync();
        var newest=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=q=>{Assert.Equal("Cancelled",q.Status);Assert.Equal(1,q.Page);return newest.Task;};
        vm.SelectedStatus=vm.StatusOptions.Single(s=>s.Code=="Cancelled");Assert.True(vm.IsBusy);
        newest.SetResult(new([Detail(72,"Cancelled").Request],1,1,25));await FilterFinished(vm);var message=vm.StatusMessage;
        if(oldFails)old.SetException(new AuthenticationApiException("old error",HttpStatusCode.ServiceUnavailable));else old.SetResult(new([Detail(71,"Approved").Request],60,2,25));
        await oldLoad;Assert.Equal("Cancelled",vm.RequestItems.Single().Status);Assert.Equal(message,vm.StatusMessage);Assert.Contains("Trang 1",vm.PageText);
    });
    [Fact]public void SelectingAnotherStatusSupersedesPendingStatusWithoutSendingOldFallback()=>Sta(async()=>
    {
        var api=new Api();var vm=new TransportRequestListViewModel(api);await vm.LoadAsync();var first=new TaskCompletionSource<TransportRequestPageResponse>();var queries=new List<string?>();
        api.Page=q=>{queries.Add(q.Status);return q.Status=="Approved"?first.Task:Task.FromResult(new TransportRequestPageResponse([Detail(73,"Rejected").Request],1,1,25));};
        vm.SelectedStatus=vm.StatusOptions.Single(s=>s.Code=="Approved");vm.SelectedStatus=vm.StatusOptions.Single(s=>s.Code=="Rejected");await FilterFinished(vm);
        first.SetResult(new([],60,3,25));await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(new[]{"Approved","Rejected"},queries);Assert.Equal("Rejected",vm.RequestItems.Single().Status);
    });
    [Fact]public void StatusComboBindingAppliesSelectionAndRemainsUsableDuringReads()=>Sta(async()=>
    {
        var api=new Api{Page=q=>Task.FromResult(new TransportRequestPageResponse([Detail(71,q.Status??"Approved").Request],1,q.Page,25))};var vm=new TransportRequestListViewModel(api);var view=new RequestView(vm);var window=new Window{Content=view,Width=1000,Height=700,ShowInTaskbar=false};
        try
        {
            window.Show();await vm.LoadAsync();var combo=(ComboBox)view.FindName("RequestStatusFilter");window.UpdateLayout();
            Assert.Equal("Tất cả trạng thái",combo.Text);
            Assert.NotNull(combo.Template.FindName("PART_Popup",combo));
            Keyboard.Focus(combo);
            var toggle=(ToggleButton)combo.Template.FindName("StatusToggle",combo);
            Assert.Equal(36,combo.ActualHeight);
            Assert.True(combo.ActualWidth>=230);
            Assert.InRange(Math.Abs(toggle.ActualWidth-combo.ActualWidth),0,1);
            Assert.InRange(Math.Abs(toggle.ActualHeight-combo.ActualHeight),0,1);
            var togglePeer=new ToggleButtonAutomationPeer(toggle);
            ((IToggleProvider)togglePeer.GetPattern(PatternInterface.Toggle)).Toggle();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(combo.IsDropDownOpen);
            var choice=(ComboBoxItem)combo.ItemContainerGenerator.ContainerFromItem(vm.StatusOptions.Single(s=>s.Code=="Cancelled"));
            Assert.NotNull(choice);
            var scroll=(ScrollViewer)combo.Template.FindName("StatusItemsScroll",combo);
            scroll.ScrollToBottom(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); scroll.UpdateLayout();
            var lastBottom=choice.TranslatePoint(new Point(0,choice.ActualHeight),scroll).Y;
            Assert.InRange(scroll.ActualHeight-lastBottom, -1, 4);
            var comboPeer=new ComboBoxAutomationPeer(combo);
            var peer=Assert.Single(comboPeer.GetChildren(),p=>p is ItemAutomationPeer item && Equals(item.Item,choice.Content));
            var selection=Assert.IsAssignableFrom<ISelectionItemProvider>(peer.GetPattern(PatternInterface.SelectionItem));
            selection.Select();
            combo.IsDropDownOpen=false;
            await FilterFinished(vm);Assert.Equal("Cancelled",vm.SelectedStatus!.Code);Assert.Equal("Cancelled",vm.RequestItems.Single().Status);
            var pending=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=_=>pending.Task;var load=vm.LoadAsync();Assert.True(combo.IsEnabled);Keyboard.Focus(combo);combo.IsDropDownOpen=true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);Assert.True(combo.IsDropDownOpen);Assert.Equal("Đã hủy",combo.Text);combo.IsDropDownOpen=false;Capture(window,"list-cancelled-focus-1000x700");
            pending.SetResult(new([Detail(71,"Cancelled").Request],1,1,25));await load;
        }
        finally{window.Close();}
    });
}

public sealed partial class TransportRequestApiClientTests
{
    [Fact]
    public async Task RootScopeIsExplicitlySerializedAndDefaultSharedScopeRemainsUnchanged()
    {
        var handler=new Handler(request=>
        {Assert.Contains("scope=Roots",request.RequestUri!.Query);return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new TransportRequestPageResponse([],0,1,25))});});
        await Client(handler).GetPageAsync(new(){Scope="Roots"});Assert.Equal(1,handler.Calls);
    }
    [Theory][InlineData(null)][InlineData("")][InlineData(" ")][InlineData("Cancelled")]
    public async Task StatusQueryOmitsAllAndEncodesActualStatus(string? status)
    {
        var handler=new Handler(request=>
        {
            var query=request.RequestUri!.Query;
            if(string.IsNullOrWhiteSpace(status))Assert.DoesNotContain("status=",query);else Assert.Contains("status=Cancelled",query);
            Assert.Contains("search=A%26B",query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new TransportRequestPageResponse([],0,1,25))});
        });
        await Client(handler).GetPageAsync(new(){Status=status,Search="A&B"});Assert.Equal(1,handler.Calls);
    }
}
