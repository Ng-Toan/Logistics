using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.TransportRequests;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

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
