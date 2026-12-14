using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.TransportRequests;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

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
            window.Show();await Idle();window.UpdateLayout();var tabs=(TabControl)window.FindName("DetailTabs");Assert.Equal(6,tabs.Items.Count);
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
