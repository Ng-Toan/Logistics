using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Contract editor window")]
public sealed class TripDetailPresentationTests
{
    [Fact]public void Completion_keeps_remaining_cargo_without_link_that_reopens_redelivery_manager()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var panel=new TripCompletionPanel(api,30,()=>true);
        var window=new Window{Content=panel,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();await Idle();
            Assert.DoesNotContain(All<Button>(panel),b=>Equals(b.Content,"Mở Quản lý giao bổ sung"));
            Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Hàng cần xử lý tiếp");
            Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Đã lấy chưa giao");
            Assert.True(Button(panel,"Tải lại kiểm tra").IsEnabled);Assert.True(Button(panel,"Hoàn tất chuyến").IsEnabled);
            Assert.Equal(0,api.CompletionWrites);Assert.Empty(window.OwnedWindows.Cast<Window>());
        }
        finally{window.Close();panel.Dispose();}
    });

    [Fact]public void Fulfillment_hides_only_current_trip_and_keeps_other_trip_navigation()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var calls=new List<long>();
        var panel=new FulfillmentPanel{AllowTripNavigation=true,CurrentTripId=31,TripNavigation=calls.Add,
            Progress=new RequestFulfillment{RequestId=71,RequestStatus="DRAFT",RootRequestId=71,RootRequestCode="REQ-71",RootStatus="DRAFT",
                Executions=[new(71,"REQ-71","DRAFT",false,31,"TRIP-31","Completed","Partial",false,false),new(72,"REQ-72","DRAFT",true,32,"TRIP-32","InProgress","Unknown",false,false)]}};
        Assert.DoesNotContain(All<Button>(panel),b=>Equals(b.Content,"Mở chuyến TRIP-31"));
        Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Đang xem chuyến này");
        Click(panel,"Mở chuyến TRIP-32");Assert.Equal(new long[]{32},calls);
        panel.CurrentTripId=32;
        Assert.DoesNotContain(All<Button>(panel),b=>Equals(b.Content,"Mở chuyến TRIP-32"));
        Click(panel,"Mở chuyến TRIP-31");Assert.Equal(new long[]{32,31},calls);await Task.CompletedTask;
    });

    [Fact]public void Detail_tabs_are_reachable_without_duplicate_assignment_footer_or_stretched_close()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();var window=new TripDetailWindow(api,91,true){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();await Idle();window.UpdateLayout();var tabs=(TabControl)window.FindName("DetailTabs");Assert.Equal(7,tabs.Items.Count);
            var panel=(TripAssignmentPanel)window.FindName("OperationalPanel");
            Assert.Equal(Visibility.Collapsed,((Border)panel.FindName("AssignmentFooter")).Visibility);
            foreach(var tab in tabs.Items.Cast<TabItem>())
            {
                tabs.SelectedItem=tab;await Idle();window.UpdateLayout();
                Assert.True(((FrameworkElement)tab.Content).IsVisible,$"Tab is not visible: {tab.Header}");
                var close=(Button)window.FindName("DetailClose");Assert.InRange(close.ActualWidth,88,150);Assert.Equal(38,close.ActualHeight);
                Assert.Equal(Colors.White,Assert.IsType<SolidColorBrush>(close.Background).Color);
                Assert.Single(All<Button>(window),b=>b.IsVisible&&Equals(b.Content,"Đóng"));
            }
            window.Width=740;await Idle();window.UpdateLayout();
            var root=(FrameworkElement)window.Content;var button=(Button)window.FindName("DetailClose");var point=button.TranslatePoint(new Point(0,0),root);
            Assert.True(point.X+button.ActualWidth<=root.ActualWidth+1);Assert.True(point.Y+button.ActualHeight<=root.ActualHeight+1);
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));Assert.False(window.IsVisible);
        }
        finally{window.Close();}
    });

    [Fact]public void Standalone_assignment_keeps_its_own_controls()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var panel=new TripAssignmentPanel();
        Assert.Equal(Visibility.Visible,((Border)panel.FindName("AssignmentFooter")).Visibility);
        Assert.Equal(Visibility.Visible,((Border)panel.FindName("AssignmentStatusStrip")).Visibility);await Task.CompletedTask;
    });

    [Fact]public void Trip_context_keeps_one_root_link_and_one_distinct_supplement_link()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var calls=new List<long>();
        var progress=new RequestFulfillment{RequestId=71,RequestStatus="IN_PROGRESS",RootRequestId=71,RootRequestCode="REQ-71",RootStatus="IN_PROGRESS",
            Executions=[new(71,"REQ-71","IN_PROGRESS",false,31,"TRIP-31","AwaitingReconciliation","Partial",false,false),new(72,"REQ-72","DRAFT",true,null,null,null,"Unknown",false,false)]};
        var panel=new FulfillmentPanel{CurrentTripId=31,AllowTripNavigation=true,RequestNavigation=calls.Add,Progress=progress};
        Click(panel,"Mở yêu cầu gốc REQ-71");Click(panel,"Mở hồ sơ");
        Assert.Equal(new long[]{71,72},calls);
        Assert.Single(All<Button>(panel),b=>Equals(b.Content,"Mở hồ sơ"));
        Assert.DoesNotContain(All<Button>(panel),b=>Equals(b.Content,"Mở chuyến TRIP-31"));
        // Request and contract screens retain their existing navigation behavior.
        panel.CurrentTripId=0;Assert.Equal(2,All<Button>(panel).Count(b=>Equals(b.Content,"Mở hồ sơ")));await Task.CompletedTask;
    });

    [Fact]public void Trip_from_maximized_owner_fills_same_area_without_exposing_owner_footer()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();
        var owner=new Window{Content=new TextBlock{Text="Source footer fixture"},Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        TripDetailWindow? child=null;
        try
        {
            owner.Show();owner.WindowState=WindowState.Maximized;await Idle();
            child=TripDetailWindow.OpenOrActivate(93,owner,id=>new TripDetailWindow(api.Detail(id)){Opacity=0,ShowInTaskbar=false,ShowActivated=false});
            await Idle();owner.UpdateLayout();child.UpdateLayout();
            Assert.Equal(WindowState.Maximized,child.WindowState);
            Assert.True(child.ActualHeight>=owner.ActualHeight-2,$"Trip height {child.ActualHeight}, owner height {owner.ActualHeight}");
            Assert.True(child.ActualWidth>=owner.ActualWidth-2);
            Assert.Single(All<Button>(child),b=>b.IsVisible&&Equals(b.Content,"Đóng"));
            child.Close();Assert.True(owner.IsVisible);
        }
        finally{child?.Close();owner.Close();}
    });
}

[Collection("Contract editor window")]
public sealed class TripDetailNavigationTests
{
    private static async Task Idle()=>await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    [Fact]public void Repeated_clicks_reuse_pending_trip_then_restore_and_allow_reopening()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();var pending=new TaskCompletionSource<TripDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.GetOverride=_=>pending.Task;
        var created=new List<TripDetailWindow>();
        TripDetailWindow Create(long id)
        {
            var window=new TripDetailWindow(api,id,false){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            created.Add(window);return window;
        }
        try
        {
            var first=TripDetailWindow.OpenOrActivate(71,null,Create);await Idle();
            Assert.Null(first.DataContext);var reads=api.Calls.Count(c=>c=="get:71");Assert.True(reads>0);
            for(var i=0;i<30;i++)Assert.Same(first,TripDetailWindow.OpenOrActivate(71,null,Create));
            await Idle();Assert.Single(created);Assert.Equal(reads,api.Calls.Count(c=>c=="get:71"));
            pending.SetResult(api.Detail(71));await Idle();Assert.NotNull(first.DataContext);
            first.WindowState=WindowState.Minimized;
            Assert.Same(first,TripDetailWindow.OpenOrActivate(71,null,Create));Assert.NotEqual(WindowState.Minimized,first.WindowState);
            first.Close();
            var reopened=TripDetailWindow.OpenOrActivate(71,null,Create);await Idle();
            Assert.NotSame(first,reopened);Assert.Equal(2,created.Count);
        }
        finally
        {
            pending.TrySetResult(api.Detail(71));foreach(var window in created)window.Close();await Idle();
        }
    });

    [Fact]public void Different_trip_ids_have_separate_windows_and_reuse_across_entry_points()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();var created=new List<TripDetailWindow>();
        TripDetailWindow Create(long id)
        {
            var window=new TripDetailWindow(api.Detail(id)){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            created.Add(window);return window;
        }
        try
        {
            var first=TripDetailWindow.OpenOrActivate(71,null,Create);
            var second=TripDetailWindow.OpenOrActivate(72,null,Create);
            Assert.NotSame(first,second);Assert.Equal(2,created.Count);
            // A second screen that links to the same trip reuses the registered window.
            Assert.Same(first,TripDetailWindow.OpenOrActivate(api,71,true));Assert.Equal(2,created.Count);
        }
        finally{foreach(var window in created)window.Close();}await Task.CompletedTask;
    });

    [Fact]public void Already_opened_legacy_trip_is_reused_and_duplicate_does_not_read_again()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();
        var first=new TripDetailWindow(api,73,false){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        var duplicate=new TripDetailWindow(api,73,false){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        var closed=false;duplicate.Closed+=(_,_)=>closed=true;
        try
        {
            first.Show();await Idle();var reads=api.Calls.Count(c=>c=="get:73");
            Assert.Same(first,TripDetailWindow.OpenOrActivate(api,73,false));
            duplicate.Show();await Idle();Assert.True(closed);
            Assert.Equal(reads,api.Calls.Count(c=>c=="get:73"));
        }
        finally{duplicate.Close();first.Close();await Idle();}
    });
}

public sealed class TripOperationalPresentationTests
{
    private static TripSummaryResponse Row=>new(1,"TRIP-000001",2,"REQ-000002","Fixture","Completed",DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddHours(1),4,1,1);
    [Fact]public void CompletedPartialTripShowsPerformerWithoutInventingCurrentAssignment()
    {
        var source=Row with{PerformedDriverName="Driver who performed",DeliveryOutcome="Partial",WorkCompletedAt=DateTimeOffset.UtcNow,HasAssignmentHistory=true};
        var row=new TripListRow(source);Assert.Equal("Driver who performed",row.Driver);Assert.Null(row.Source.CurrentDriverId);Assert.Equal("Đã hoàn thành",row.Status);Assert.Equal("Giao một phần",row.DeliveryOutcome);
        Assert.Equal("Chưa xác định người thực hiện",new TripListRow(Row).Driver);
        Assert.Equal("Chưa có phân công hiện tại",new TripListRow(Row with{Status="WaitingAssignment",HasAssignmentHistory=true}).Driver);
    }
    [Fact]public void DeliveryResultFilterIsIndependentFromOperationalStatus()=>TripPlanningWorkflowTests.Sta(async()=>{
        using var model=new TripListViewModel(new TripWorkflowFixtureApi(),true);model.Trips.Add(new(Row with{DeliveryOutcome="Partial"}));model.Trips.Add(new(Row with{Id=2,Status="AwaitingReconciliation",DeliveryOutcome="Partial"}));model.Trips.Add(new(Row with{Id=3,DeliveryOutcome="Full"}));
        model.Outcome="Partial";Assert.Equal(2,model.View.Cast<TripListRow>().Count());model.Status="Completed";Assert.Single(model.View.Cast<TripListRow>());Assert.Equal("Giao một phần",model.View.Cast<TripListRow>().Single().DeliveryOutcome);await Task.CompletedTask;
    });
}
