using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Contract editor window")]
public sealed class RedeliverySourceLayoutTests
{
    private static RedeliverySourceWindow Window(RedeliveryFixtureApi api,int index,Action<RedeliverySaved>? open=null,Func<Task>? changed=null)
        => new(api,api.Sources[index],changed??(()=>Task.CompletedTask),open??(_=>{})){Opacity=0,ShowInTaskbar=false,ShowActivated=false};

    [Fact]public void Exhausted_source_keeps_history_actions_white_and_does_not_claim_delivery_complete()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var opened=new List<RedeliverySaved>();var window=Window(api,1,opened.Add);
        try
        {
            window.Show();await Idle();window.UpdateLayout();
            Assert.False(Button(window,"Tạo yêu cầu giao bổ sung").IsEnabled);
            Assert.Contains(All<TextBlock>(window),t=>t.Text=="0 bao / 0 kg");
            Assert.Contains(All<TextBlock>(window),t=>t.Text.Contains("Đây chưa phải xác nhận đã giao xong."));
            var table=All<Grid>(window).Single(g=>g.Name=="RedeliveryHistoryGrid");Assert.Equal(2,table.RowDefinitions.Count);
            foreach(var label in new[]{api.Sources[1].TripCode,api.Sources[1].RequestCode,"Mở hồ sơ"})
            {
                var button=Button(window,label);Assert.Equal(Colors.White,Assert.IsType<SolidColorBrush>(button.Background).Color);
                Assert.Same(window.FindResource("WorkspaceToolbarButton"),button.Style);
            }
            Click(window,"Mở hồ sơ");var saved=Assert.Single(opened);Assert.Equal(22,saved.RequestId);Assert.Equal("ReadyForDispatch",saved.Status);
            WeightOnlyUiAssertions.NoVolumeFields((FrameworkElement)window.Content);
        }
        finally{window.Close();}
    });

    [Fact]public void Reload_rebuilds_history_from_latest_source_and_updates_create_availability()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var opened=new List<RedeliverySaved>();var changes=0;
        var window=Window(api,0,opened.Add,()=>{changes++;return Task.CompletedTask;});
        try
        {
            window.Show();await Idle();Assert.True(Button(window,"Tạo yêu cầu giao bổ sung").IsEnabled);
            var original=api.Sources[0];
            api.Sources[0]=original with{CargoName="Hàng đã cập nhật",ReservedQuantity=original.Quantity,ReservedWeightKg=original.WeightKg!.Value,
                Children=[new(21,"REQ-000021","Cancelled",null,5,10),new(25,"REQ-000025","Draft",null,original.Quantity,original.WeightKg.Value)]};
            Click(window,"Tải lại nguồn");await Idle();window.UpdateLayout();
            Assert.Equal(1,changes);Assert.False(Button(window,"Tạo yêu cầu giao bổ sung").IsEnabled);
            Assert.Contains(All<TextBlock>(window),t=>t.Text==$"Hàng đã cập nhật · {original.CargoCode}");
            var links=All<Button>(window).Where(b=>Equals(b.Content,"Mở hồ sơ")).ToArray();Assert.Equal(2,links.Length);
            foreach(var link in links)link.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.Equal(new long[]{21,25},opened.Select(s=>s.RequestId));Assert.Equal(new[]{"Cancelled","Draft"},opened.Select(s=>s.Status));
            Assert.Contains(All<TextBlock>(window),t=>t.Text.Contains("REQ-000025")&&t.Text.Contains("Đây chưa phải xác nhận đã giao xong"));
        }
        finally{window.Close();}
    });

    [Theory][InlineData(2)][InlineData(3)]
    public void Missing_weight_and_pending_confirmation_remain_blocked(int index)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var window=Window(api,index);
        try
        {
            window.Show();await Idle();Assert.False(Button(window,"Tạo yêu cầu giao bổ sung").IsEnabled);
            Assert.DoesNotContain(All<Grid>(window),g=>g.Name=="RedeliveryHistoryGrid");
            Assert.Contains(All<TextBlock>(window),t=>t.Text=="Chưa có hồ sơ giao bổ sung từ nguồn này.");
            if(index==2)Assert.True(Button(window,"Bổ sung khối lượng nguồn").IsEnabled);
            else Assert.Contains(All<TextBlock>(window),t=>t.Text=="Chờ xác nhận Kho");
        }
        finally{window.Close();}
    });

    [Fact]public void Narrow_window_stacks_sections_and_keeps_footer_buttons_inside_window()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var window=Window(api,0);
        try
        {
            window.Width=1180;window.Height=Math.Min(850,SystemParameters.WorkArea.Height-32);window.Show();await Idle();window.UpdateLayout();
            var grid=All<Grid>(window).Single(g=>g.Name=="SourceSummaryGrid");var cards=grid.Children.Cast<Border>().ToArray();
            Assert.Equal(1,Grid.GetColumn(cards[1]));Assert.Equal(0,Grid.GetRow(cards[1]));
            window.Width=700;await Idle();window.UpdateLayout();Assert.Equal(0,Grid.GetColumn(cards[1]));Assert.Equal(1,Grid.GetRow(cards[1]));
            var content=(FrameworkElement)window.Content;
            foreach(var label in new[]{"Tạo yêu cầu giao bổ sung","Tải lại nguồn","Đóng"})
            {
                var button=Button(window,label);var point=button.TranslatePoint(new Point(0,0),content);
                Assert.InRange(point.X,0,content.ActualWidth);Assert.True(point.X+button.ActualWidth<=content.ActualWidth+1);
                Assert.InRange(point.Y,0,content.ActualHeight);Assert.True(point.Y+button.ActualHeight<=content.ActualHeight+1);
            }
        }
        finally{window.Close();}
    });
}
