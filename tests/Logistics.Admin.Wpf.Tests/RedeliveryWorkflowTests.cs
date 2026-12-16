using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RedeliveryWorkflowTests
{
    internal static IEnumerable<T> All<T>(DependencyObject root) where T:DependencyObject
    {
        if(root is T match)yield return match;
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())foreach(var item in All<T>(child))yield return item;
    }
    internal static Button Button(DependencyObject root,string text)=>All<Button>(root).Single(b=>Equals(b.Content,text));
    internal static TextBox Field(DependencyObject root,string label)=>All<StackPanel>(root).Where(p=>p.Children.OfType<TextBlock>().Any(t=>t.Text==label)).SelectMany(p=>p.Children.OfType<TextBox>()).Single();
    internal static void Click(DependencyObject root,string text)=>Button(root,text).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    internal static async Task Idle()=>await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    [Theory]
    [InlineData("2",2)] [InlineData("2,5",2.5)] [InlineData("3.125",3.125)] [InlineData("0,001",0.001)]
    public void DecimalEntryNeverUsesGrouping(string text,double expected)
    {Assert.True(RedeliveryPresentation.TryNumber(text,out var value));Assert.Equal((decimal)expected,value);Assert.True(RedeliveryPresentation.TryNumber(RedeliveryPresentation.Number(value),out var roundtrip));Assert.Equal(value,roundtrip);}
    [Fact] public void AmbiguousGroupingIsRejectedAndDisplayPreservesPrecision()
    {Assert.False(RedeliveryPresentation.TryNumber("1.234,567",out _));Assert.Equal("2",RedeliveryPresentation.Number(2));Assert.Equal("1,234",RedeliveryPresentation.Number(1.234m));}
    [Fact] public void OptionalDesiredTimeUsesVietnamOffset()
    {Assert.Null(RedeliveryPresentation.Desired(null,8,0));var actual=RedeliveryPresentation.Desired(new DateTime(2030,1,7),8,35)!.Value;Assert.Equal(TimeSpan.FromHours(7),actual.Offset);Assert.Equal(1,actual.UtcDateTime.Hour);Assert.Equal(35,actual.Minute);}
    [Fact] public void SourceReasonsAndMixedParentsRemainDistinct()
    {
        var api=new RedeliveryFixtureApi();Assert.Equal(new[]{3,4,2,1,3},api.Sources.Select(RedeliveryPresentation.StateKey));
        Assert.NotNull(RedeliveryPresentation.SelectionReason([]));Assert.Null(RedeliveryPresentation.SelectionReason([api.Sources[0],api.Sources[4]]));Assert.Contains("yêu cầu cha",RedeliveryPresentation.SelectionReason([api.Sources[0],api.Sources[1]]));
        Assert.Equal(0,RedeliveryPresentation.StateKey(api.Sources[0] with{ReservedQuantity=20,ReservedWeightKg=49}));
    }
    [Fact] public void SelectionRefreshAndViewReopenKeepIdsAndIgnoreLateResponses()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var view=new RedeliveryView(api);var window=new Window{Content=view};window.Show();await Idle();
        try
        {
            var grid=All<DataGrid>(view).Single(g=>g.Name=="SourceGrid");Assert.False(Button(view,"Xem chi tiết").IsEnabled);grid.SelectedItem=grid.Items[0];
            grid.SelectedItems.Add(grid.Items[4]);Assert.True(Button(view,"Tạo yêu cầu giao bổ sung").IsEnabled);
            api.Sources.Reverse();await view.ReloadAsync();Assert.Equal(new long[]{1,5},grid.SelectedItems.Cast<RedeliverySourceRow>().Select(r=>r.Source.ItemId).Order().ToArray());
            grid.SelectedItems.Add(grid.Items.Cast<RedeliverySourceRow>().Single(r=>r.Source.ItemId==2));Assert.False(Button(view,"Tạo yêu cầu giao bổ sung").IsEnabled);
            All<TextBox>(view).Single(t=>t.Name=="SourceSearch").Text="khong-co-ket-qua";Assert.Empty(grid.Items.Cast<object>());Assert.Contains(All<TextBlock>(view),t=>t.Text.Contains("Không có nguồn phù hợp"));All<TextBox>(view).Single(t=>t.Name=="SourceSearch").Clear();
            api.Load=_=>throw new AuthenticationApiException("Không thể kết nối tới API Logistics.");await view.ReloadAsync();Assert.Equal(5,grid.Items.Count);Assert.Contains(All<TextBlock>(view),t=>t.Text.Contains("Chọn Làm mới"));api.Load=null;
            var late=new TaskCompletionSource<IReadOnlyList<WarehouseSource>>();api.Load=_=>late.Task;var pending=view.ReloadAsync();
            window.Content=null;api.Load=null;window.Content=view;await Idle();late.SetResult([]);await pending;
            Assert.Equal(5,grid.Items.Count);
        }
        finally {window.Close();}
    });
    [Fact] public void WholePartialAndDoubleSubmitUseOriginalDecimals()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var pending=new TaskCompletionSource<RedeliverySaved>();api.Create=()=>pending.Task;
        var window=new RedeliveryCreateWindow(api,[api.Sources[0]],_=>Task.CompletedTask);window.Show();
        try
        {
            Assert.Equal("15",Field(window,"Số lượng (thùng)").Text);Assert.Equal("40",Field(window,"Khối lượng (kg)").Text);
            All<RadioButton>(window).Single(r=>Equals(r.Content,"Một phần")).IsChecked=true;Assert.Empty(Field(window,"Khối lượng (kg)").Text);
            Field(window,"Số lượng (thùng)").Text="2,5";Field(window,"Khối lượng (kg)").Text="3,125";Field(window,"Người liên hệ tại Kho *").Text="Kho fixture";Field(window,"Điện thoại tại Kho *").Text="0901234567";
            Click(window,"Tạo yêu cầu giao bổ sung");Click(window,"Tạo yêu cầu giao bổ sung");Assert.Equal(1,api.CreateCalls);Assert.Equal(2.5m,api.LastCreate!.Items[0].Quantity);Assert.Equal(3.125m,api.LastCreate.Items[0].WeightKg);Assert.Null(api.LastCreate.Items[0].VolumeM3);
            window.Close();pending.SetResult(api.Saved);await Idle();
        }
        finally {window.Close();}
    });
    [Fact] public void ConflictKeepsFieldsAndTimeoutNeverRetriesWithNewCommand()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var window=new RedeliveryCreateWindow(api,[api.Sources[0]],_=>Task.CompletedTask);window.Show();
        try
        {
            Field(window,"Người liên hệ tại Kho *").Text="Kho fixture";Field(window,"Điện thoại tại Kho *").Text="0901234567";
            api.Create=()=>throw new AuthenticationApiException("Nguồn thay đổi",HttpStatusCode.Conflict);
            Click(window,"Tạo yêu cầu giao bổ sung");await Idle();api.Sources[0]=api.Sources[0] with{ReservedQuantity=4,ReservedWeightKg=9,RowVersion=3};
            Click(window,"Tải lại nguồn");await Idle();Assert.Equal("Kho fixture",Field(window,"Người liên hệ tại Kho *").Text);Assert.Equal("40",Field(window,"Khối lượng (kg)").Text);Assert.True(All<RadioButton>(window).Single(r=>Equals(r.Content,"Một phần")).IsChecked);
            api.Create=()=>
            {
                // Server committed, then the client lost the response. Readback must never resubmit.
                var source=api.Sources[0];api.Sources[0]=source with{ReservedQuantity=19,ReservedWeightKg=49,Children=[..source.Children,new(23,"REQ-000023","Draft",null,15,40)]};
                throw new AuthenticationApiException("Chưa rõ kết quả",isTimeout:true){OutcomeUnknown=true};
            };
            Click(window,"Tạo yêu cầu giao bổ sung");await Idle();
            Assert.Equal(2,api.CreateCalls);Assert.False(Button(window,"Tạo yêu cầu giao bổ sung").IsEnabled);
            Click(window,"Tải lại nguồn");await Idle();Click(window,"Tạo yêu cầu giao bổ sung");Assert.Equal(2,api.CreateCalls);Assert.Contains(api.Sources[0].Children,c=>c.RequestId==23);
        }
        finally {window.Close();}
    });
    [Fact] public void RecordMovesFromDraftToReadyAndPrioritizesExistingTrip()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var window=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);window.Show();await Idle();
        try
        {
            Assert.True(Button(window,"Lưu lượng nháp").IsEnabled);Field(window,"Khối lượng (kg)").Text="35,125";Click(window,"Lưu lượng nháp");await Idle();Assert.Equal(35.125m,api.Saved.Items![0].WeightKg);
            Click(window,"Kiểm tra và xác nhận sẵn sàng");await Idle();Assert.Equal("ReadyForDispatch",api.Saved.Status);Assert.True(Button(window,"Tạo chuyến / lập kế hoạch").IsEnabled);
            api.HasTrip=true;Click(window,"Tải lại hồ sơ");await Idle();Assert.False(Button(window,"Tạo chuyến / lập kế hoạch").IsEnabled);Assert.True(Button(window,"Mở chuyến đã có").IsEnabled);Assert.False(Button(window,"Lưu lượng nháp").IsEnabled);
        }
        finally {window.Close();}
    });
    [Fact] public void LegacyMeasurementReloadsSourceWithoutChangingHandoverQuantity()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var refreshed=false;var window=new RedeliveryMeasurementWindow(api,api.Sources[2],()=>{refreshed=true;return Task.CompletedTask;});window.Show();
        try
        {
            Click(window,"Lưu");Assert.Null(api.Sources[2].WeightKg);
            Field(window,"Tổng khối lượng của phần hàng đang có tại Kho (kg)").Text="5,125";Field(window,"Căn cứ xác minh").Text="Biên bản cân fixture";Click(window,"Lưu");await Idle();
            Assert.True(refreshed);Assert.Equal(5.125m,api.Sources[2].WeightKg);Assert.Equal(2.5m,api.Sources[2].Quantity);Assert.Equal(3,RedeliveryPresentation.StateKey(api.Sources[2]));
        }
        finally {window.Close();}
    });
    [Fact] public void CancelRequiresReasonAndConfirmationThenReloadsReleasedSource()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();await api.CreateRedeliveryAsync(new(Guid.NewGuid(),11,[new(1,2,15,40,1.5m)]));
        var confirmed=false;var changes=0;
        var window=new RedeliveryRecordWindow(api,api.Saved,()=>{changes++;return Task.CompletedTask;},confirmCancellation:_=>confirmed);window.Show();await Idle();
        try
        {
            Click(window,"Hủy hồ sơ");await Idle();Assert.Equal("Draft",api.Saved.Status);
            Field(window,"Lý do hủy hồ sơ *").Text="Khách đổi lịch";Click(window,"Hủy hồ sơ");await Idle();Assert.Equal("Draft",api.Saved.Status);
            confirmed=true;Click(window,"Hủy hồ sơ");await Idle();Assert.Equal("Cancelled",api.Saved.Status);Assert.Equal(5,api.Sources[0].ReservedQuantity);Assert.Equal(1,changes);Assert.False(Button(window,"Hủy hồ sơ").IsEnabled);
        }
        finally {window.Close();}
    });
    [Fact] public void RecordRefreshPreservesEnteredDecimalsAgainstNewVersions()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var window=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);window.Show();await Idle();
        try
        {
            Field(window,"Khối lượng (kg)").Text="35,125";api.Saved=api.Saved with{RowVersion=99};Click(window,"Tải lại hồ sơ");await Idle();
            Assert.Equal("35,125",Field(window,"Khối lượng (kg)").Text);Click(window,"Lưu lượng nháp");await Idle();Assert.Equal(100,api.Saved.RowVersion);Assert.Equal(35.125m,api.Saved.Items![0].WeightKg);
        }
        finally {window.Close();}
    });
}
