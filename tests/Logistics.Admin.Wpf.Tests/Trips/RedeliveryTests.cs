using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Trips;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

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

    [Fact]
    public void SourceSearchTrimsWhitespaceAndDataErrorsHaveASelectableFilter() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new RedeliveryFixtureApi();
        var corrupt = api.Sources[0] with { ItemId = 99, ReservedQuantity = 20, ReservedWeightKg = 49 };
        api.Sources.Add(corrupt);
        var view = new RedeliveryView(api);
        var window = new Window { Content = view, Width = 1080, Height = 720, ShowInTaskbar = false };
        try
        {
            window.Show();
            await Idle();
            var grid = All<DataGrid>(view).Single(g => g.Name == "SourceGrid");
            var search = All<TextBox>(view).Single(t => t.Name == "SourceSearch");
            search.Text = "  " + api.Sources[0].CargoCode + "  ";
            Assert.Contains(grid.Items.Cast<RedeliverySourceRow>(), r => r.Source.ItemId == api.Sources[0].ItemId);
            search.Text = "   ";
            Assert.Equal(api.Sources.Count, grid.Items.Count);

            var filter = All<ComboBox>(view).Single(c => c.Name == "SourceStateFilter");
            filter.SelectedItem = "Cần kiểm tra dữ liệu";
            Assert.Equal(99, Assert.IsType<RedeliverySourceRow>(Assert.Single(grid.Items.Cast<object>())).Source.ItemId);
            filter.SelectedIndex = 0;
            Assert.Equal(api.Sources.Count, grid.Items.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void PageHeadingStaysVisibleWhenSwitchingToRedeliveryRecords() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var view = new RedeliveryView(new RedeliveryFixtureApi());
        var window = new Window { Content = view, Width = 1080, Height = 720, ShowInTaskbar = false };
        window.Show();
        try
        {
            await Idle();
            var heading = Assert.Single(All<TextBlock>(view), t => t.Text == "Quản lý giao bổ sung");
            var tabs = Assert.Single(All<TabControl>(view));
            Assert.Same(view.FindResource("WorkspaceTabControl"), tabs.Style);
            tabs.SelectedIndex = 1;
            await Idle();
            Assert.Same(heading, Assert.Single(All<TextBlock>(view), t => t.Text == "Quản lý giao bổ sung"));
            Assert.Contains(All<DataGrid>(view), grid => grid.Name == "RedeliveryRecordsGrid");
        }
        finally { window.Close(); }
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

public sealed class RedeliveryValidationRegressionTests
{
    private static RedeliveryFixtureApi Fixture()
    {
        var api=new RedeliveryFixtureApi();api.Sources=[api.Sources[0] with{Quantity=4,WeightKg=4,ReservedQuantity=0,ReservedWeightKg=0,Children=[]}];return api;
    }
    private static bool HasFieldError(TextBox field,string text)=>((StackPanel)field.Parent).Children.OfType<TextBlock>().Any(t=>t.Text.Contains(text));
    private static void Contact(RedeliveryCreateWindow window,string name="Kho fixture")
    {Field(window,"Người liên hệ tại Kho *").Text=name;Field(window,"Điện thoại tại Kho *").Text="0901234567";}
    [Theory][InlineData("4","2")][InlineData("2","4")]
    public void CreateRejectsOneSidedBalanceBeforeSendingAndKeepsInput(string q,string kg)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=Fixture();var window=new RedeliveryCreateWindow(api,api.Sources,_=>Task.CompletedTask);window.Show();
        try
        {
            All<RadioButton>(window).Single(r=>Equals(r.Content,"Một phần")).IsChecked=true;Contact(window);
            var quantity=Field(window,"Số lượng (thùng)");var weight=Field(window,"Khối lượng (kg)");quantity.Text=q;weight.Text=kg;
            Click(window,"Tạo yêu cầu giao bổ sung");await Idle();Assert.Equal(0,api.CreateCalls);Assert.Equal(q,quantity.Text);Assert.Equal(kg,weight.Text);Assert.True(HasFieldError(weight,"Số dư"));
            Click(window,"Tải lại nguồn");await Idle();Assert.Equal(q,quantity.Text);Assert.Equal(kg,weight.Text);
            quantity.Text="1";weight.Text="2";Click(window,"Tạo yêu cầu giao bổ sung");await Idle();Assert.Equal(1,api.CreateCalls);Assert.Equal(1,api.LastCreate!.Items[0].Quantity);Assert.Equal(2,api.LastCreate.Items[0].WeightKg);
        }
        finally{window.Close();}
    });
    [Fact] public void RecordRejectsInvalidResizeAndAllowsRepairOfLegacyDraft()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=Fixture();api.Sources[0]=api.Sources[0] with{ReservedQuantity=4,ReservedWeightKg=2};api.Saved=api.Saved with{Items=[new(1,2,4,2,1)]};
        var window=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);window.Show();await Idle();
        try
        {
            Assert.Contains(All<TextBlock>(window),t=>t.Text.Contains("Cần đối chiếu"));Assert.True(Button(window,"Lưu lượng nháp").IsEnabled);
            Assert.False(Button(window,"Kiểm tra và xác nhận sẵn sàng").IsEnabled);
            Click(window,"Lưu lượng nháp");await Idle();Assert.Equal(1,api.Saved.RowVersion);Assert.Equal("4",Field(window,"Số lượng (thùng)").Text);
            Field(window,"Số lượng (thùng)").Text="2";Field(window,"Khối lượng (kg)").Text="4";Click(window,"Lưu lượng nháp");await Idle();Assert.Equal(1,api.Saved.RowVersion);
            Field(window,"Khối lượng (kg)").Text="2";Click(window,"Lưu lượng nháp");await Idle();Assert.Equal(2,api.Saved.RowVersion);Assert.Equal(2,api.Saved.Items![0].Quantity);Assert.Equal(2,api.Saved.Items[0].WeightKg);
        }
        finally{window.Close();}
    });
    [Theory][InlineData(151)][InlineData(0)]
    public void NameValidationUsesTrimAndKeepsInvalidInput(int length)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=Fixture();var window=new RedeliveryCreateWindow(api,api.Sources,_=>Task.CompletedTask);window.Show();
        try
        {
            var entered="  "+new string('N',length)+"  ";Contact(window,entered);Click(window,"Tạo yêu cầu giao bổ sung");await Idle();
            var field=Field(window,"Người liên hệ tại Kho *");Assert.Equal(0,api.CreateCalls);Assert.Equal(entered,field.Text);Assert.True(HasFieldError(field,"150"));
            field.Text="  "+new string('N',150)+"  ";Click(window,"Tạo yêu cầu giao bổ sung");await Idle();Assert.Equal(1,api.CreateCalls);Assert.Equal(new string('N',150),api.LastCreate!.PickupContactName);
        }
        finally{window.Close();}
    });
    [Fact] public void ServerFieldErrorAppearsAtWarehouseContactAndKeepsForm()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=Fixture();api.Create=()=>throw new AuthenticationApiException("Dữ liệu không hợp lệ",HttpStatusCode.BadRequest){ValidationErrors=new Dictionary<string,string[]>{{"PickupContactName",[WarehouseRedeliveryRules.ContactNameMessage]}}};
        var window=new RedeliveryCreateWindow(api,api.Sources,_=>Task.CompletedTask);window.Show();
        try
        {
            Contact(window);Click(window,"Tạo yêu cầu giao bổ sung");await Idle();Assert.Equal(1,api.CreateCalls);Assert.True(window.IsVisible);
            var field=Field(window,"Người liên hệ tại Kho *");Assert.Equal("Kho fixture",field.Text);Assert.True(HasFieldError(field,"150"));Assert.Equal("4",Field(window,"Số lượng (thùng)").Text);
            Assert.True(Button(window,"Tạo yêu cầu giao bổ sung").IsEnabled);
        }
        finally{window.Close();}
    });
    [Fact] public async Task TripClientPreservesValidationFieldsWithoutMarkingOutcomeUnknown()
    {
        using var http=new HttpClient(new ValidationHandler()){BaseAddress=new("https://fixture.invalid/")};
        var session=(IAuthenticationSession)Activator.CreateInstance(typeof(ITripApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession",true)!)!;
        session.Set(new LoginResponse(1,"admin","Admin","fixture-token",DateTimeOffset.UtcNow.AddMinutes(5),null,null,false));
        var api=(ITripApiClient)Activator.CreateInstance(typeof(ITripApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.TripApiClient",true)!,http,session)!;
        var error=await Assert.ThrowsAsync<AuthenticationApiException>(()=>api.CreateRedeliveryAsync(new(Guid.NewGuid(),11,[],PickupContactName:new string('N',151))));
        Assert.Equal(HttpStatusCode.BadRequest,error.StatusCode);Assert.False(error.OutcomeUnknown);Assert.Equal(WarehouseRedeliveryRules.ContactNameMessage,error.ValidationErrors!["PickupContactName"][0]);
    }
    private sealed class ValidationHandler:HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest){Content=JsonContent.Create(new{detail="Dữ liệu không hợp lệ",errors=new Dictionary<string,string[]>{{"PickupContactName",[WarehouseRedeliveryRules.ContactNameMessage]}}})});
    }
}
