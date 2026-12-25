using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Tracking;
using Logistics.Contracts.Realtime;
using Logistics.Contracts.Trips;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;
using System.Xml.Linq;
using System.Windows.Markup;

namespace Logistics.Admin.Wpf.Tests;
public sealed class SimulationMonitoringTests
{
    [Fact]public void StatusChipsKeepIconsIndependentColorsCountsAndNoOverviewAction()=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture();var view=new SimulationMonitoringView(api,Session(),Tiles);
        var buttons=(Dictionary<string,Button>)typeof(SimulationMonitoringView).GetField("filters",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
        Assert.Equal(5,buttons.Count);Assert.Equal(5,buttons.Values.Select(b=>b.Foreground.ToString()).Distinct().Count());
        Assert.All(buttons.Values,b=>{var stack=Assert.IsType<StackPanel>(b.Content);var icon=Assert.IsType<global::Wpf.Ui.Controls.SymbolIcon>(stack.Children[0]);Assert.NotEqual(global::Wpf.Ui.Controls.SymbolRegular.Location24,icon.Symbol);Assert.IsType<Border>(stack.Children[2]);});
        buttons["Stale"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal("Stale",view.State.Filter);
        Assert.Equal(new Thickness(2),buttons["Stale"].BorderThickness);
        var listColumn = Field<ColumnDefinition>(view, "leftColumn");
        foreach (var filter in new[] { "Moving", "Processing", "Handover", "Stale" })
        {
            buttons["All"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            buttons["All"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, listColumn.Width.Value);
            buttons[filter].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(290, listColumn.Width.Value);
            Assert.Equal(filter, view.State.Filter);
        }
        var root=(Grid)view.Content;var top=(StackPanel)root.Children[0];Assert.DoesNotContain(top.Children.OfType<Button>(),b=>b.Content is string s&&s.Contains("Tổng quan"));
        await view.StopAsync();
    });
    private sealed class Clock:TimeProvider{public DateTimeOffset Now=DateTimeOffset.Parse("2026-11-30T02:00:00Z");public override DateTimeOffset GetUtcNow()=>Now;}
    private static SimulationPosition Position(long id,long trip,long driver,DateTimeOffset at)=>new(id,trip,driver,10.77m+driver*.002m,106.69m,10,at,at);
    private static SimulationDriver Row(long id,string state="Moving",SimulationPosition? pos=null)=>new(id,"DRV-"+id,"Tài xế kiểm thử "+id,"Xe tải",100+id,"TRIP-"+(100+id),"Execution",state,"Đang tới điểm giao",pos,[100+id,200+id]);
    [Fact]public void SnapshotAndRealtimeKeepThreeDriversUniqueIgnoreRealOldDuplicateAndHistoricalContext()
    {
        var clock=new Clock();var model=new SimulationMonitorState(clock);
        model.Snapshot(new(clock.Now,[Row(1,pos:Position(1,101,1,clock.Now)),Row(2,"Processing",Position(2,102,2,clock.Now)),Row(3)]));
        model.SelectedId=1;
        Assert.False(model.Location(new(4,101,1,20,100,10,clock.Now.AddSeconds(1),false)));
        Assert.True(model.Location(new(5,101,1,10.8m,106.7m,10,clock.Now.AddSeconds(2),true,clock.Now.AddSeconds(3))));
        Assert.False(model.Location(new(5,101,1,10,106,10,clock.Now.AddSeconds(2),true)));
        Assert.False(model.Location(new(6,101,1,10,106,10,clock.Now.AddSeconds(1),true)));
        model.Snapshot(new(clock.Now,[Row(1,pos:Position(1,101,1,clock.Now)),Row(2,"Processing",Position(2,102,2,clock.Now)),Row(3)]));
        Assert.Equal(5,model.Selected!.Position!.LocationId);Assert.Equal(3,model.Drivers.Count);Assert.Null(model.Drivers[2].Position);
        model.Snapshot(new(clock.Now,[Row(1) with {TripId=201,TripCode="TRIP-201",Context="Assigned"},Row(2),Row(3)]));
        Assert.Null(model.Selected!.Position);Assert.False(model.Location(new(7,101,1,10,106,10,clock.Now.AddSeconds(3),true)));
        Assert.Equal(1,model.SelectedId);
        model.Snapshot(new(clock.Now,[Row(1) with{Context="DepotReturn",ContextStartedAt=clock.Now.AddMinutes(1)}]));
        Assert.False(model.Location(new(10,101,1,10,106,10,clock.Now,true)));
    }
    [Fact]public void AgeBoundaryIsIndependentFromWorkStateAndSearchFiltersSameRows()
    {
        var clock=new Clock();var model=new SimulationMonitorState(clock);var row=Row(1,pos:Position(1,101,1,clock.Now));
        model.Snapshot(new(clock.Now,[row,Row(2,"Handover"),Row(3,"Processing")]));clock.Now+=TimeSpan.FromSeconds(90);Assert.False(model.IsStale(row));
        clock.Now+=TimeSpan.FromMilliseconds(1);Assert.True(model.IsStale(row));Assert.Equal("Moving",row.WorkState);
        model.Filter="Stale";Assert.Single(model.Visible);model.Search="TRIP-102";Assert.Empty(model.Visible);
        model.Filter="All";Assert.Single(model.Visible);model.Search="";Assert.Equal(3,model.Visible.Count);
    }
    private sealed class Fixture:ISimulationMonitoringClient
    {
        public bool Enabled=true,FailDetail;public TaskCompletionSource<SimulationDetail>? Slow;public int CapabilityCalls;
        public SimulationDriver[]? Rows;public TaskCompletionSource<byte[]>? Image;public CancellationToken ImageToken;
        public readonly Clock Clock=new();
        public Task<SimulationCapability> CapabilityAsync(CancellationToken ct){CapabilityCalls++;return Task.FromResult(new SimulationCapability(Enabled));}
        public Task<SimulationSnapshot> SnapshotAsync(CancellationToken ct)=>Task.FromResult(new SimulationSnapshot(Clock.Now,Rows??[Row(1,pos:Position(1,101,1,Clock.Now)),Row(2,"Processing",Position(2,102,2,Clock.Now.AddMinutes(-2))),Row(3)]));
        public Task<SimulationDetail> DetailAsync(long id,CancellationToken ct)=>FailDetail?Task.FromException<SimulationDetail>(new IOException("Synthetic detail failure")):id==1&&Slow!=null?Slow.Task:Task.FromResult(Detail(id));
        public SimulationDetail Detail(long id){var row=Rows?.Single(r=>r.DriverId==id)??Row(id,pos:id==3?null:Position(id,100+id,id,Clock.Now));return new(row,"REQ-001",new(row.TripId!.Value,row.TripCode!,"Khách hàng tổng hợp","InProgress",1,Clock.Now,Clock.Now.AddHours(1),Clock.Now,null,null,
            [new(1,"Pickup","Completed","Điểm lấy kiểm thử","Người giao","0900000001",10.77m,106.69m,Clock.Now,Clock.Now,Clock.Now,false,[new(1,"L01","Hàng kiểm thử","kiện",100,100,80,80,50,50,80,80,"Lấy một phần")],[]),
             new(2,"Delivery","Partial","Điểm giao kiểm thử","Người nhận","0900000002",10.79m,106.71m,Clock.Now,Clock.Now,Clock.Now,false,[new(1,"L01","Hàng kiểm thử","kiện",100,100,80,80,50,50,50,50,"Giao một phần")],[])],null,"Chưa xác minh công ty trong fixture",null,null,null,false,true,null),
            new("stop:2","Stop","Điểm lấy kiểm thử","Điểm giao kiểm thử",600,1200,"Fixture",false,[new(10.77m,106.69m),new(10.78m,106.70m),new(10.79m,106.71m)],"fixture-route"),null);}
        // Intentionally ignores cancellation to also exercise rejection of late responses.
        public Task<byte[]> EvidenceAsync(long driver,long trip,long file,CancellationToken ct){ImageToken=ct;return Image?.Task??Task.FromException<byte[]>(new IOException("fixture evidence failure"));}
    }
    private static T Field<T>(SimulationMonitoringView view,string name)=>(T)typeof(SimulationMonitoringView).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
    private static Task ReadImage(SimulationMonitoringView view,SimulationDriver row,Action<byte[]> consume)=>(Task)typeof(SimulationMonitoringView).GetMethod("LoadEvidenceAsync",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[row,row.TripId!.Value,1L,consume])!;
    private static async Task<SimulationMonitoringView> EvidenceView(Fixture api,AuthenticationSession session)
    {
        var view=new SimulationMonitoringView(api,session,Tiles);
        typeof(SimulationMonitoringView).GetField("lifetime",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,new CancellationTokenSource());
        // Exercise actual RefreshAsync without initializing a map/browser network in lifecycle fixtures.
        typeof(SimulationMonitoringView).GetField("browser",BindingFlags.NonPublic|BindingFlags.Instance)!
            .SetValue(view, new WebView2CompositionControl { MinWidth = 1, MinHeight = 1 });
        view.State.Snapshot(await api.SnapshotAsync(default));await view.SelectAsync(1);return view;
    }
    [Fact]public void EvidenceSurvivesRepeatedDetailRefreshAndKeepsExactBytes()=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture{Image=new(TaskCreationOptions.RunContinuationsAsynchronously)};var view=await EvidenceView(api,Session());
        try{
            byte[]? received=null;var image=ReadImage(view,view.State.Selected!,b=>received=b);var scope=Field<CancellationTokenSource>(view,"evidenceContext");
            for(var i=0;i<3;i++){await view.RefreshAsync();Assert.Same(scope,Field<CancellationTokenSource>(view,"evidenceContext"));Assert.False(api.ImageToken.IsCancellationRequested);Assert.Null(Field<CancellationTokenSource?>(view,"selection"));}
            byte[] bytes=[1,3,5];api.Image.SetResult(bytes);await image;Assert.Same(bytes,received);Assert.Equal(3,view.State.Drivers.Count);
        }finally{await view.StopAsync();}
    });
    [Theory][InlineData("Driver",false)][InlineData("Trip",false)][InlineData("Context",false)][InlineData("StartedAt",false)][InlineData("Driver",true)]
    public void EvidenceRejectsLateResponseAfterContextChange(string change,bool fail)=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture{Image=new(TaskCreationOptions.RunContinuationsAsynchronously)};var view=await EvidenceView(api,Session());
        try{
            var applied=false;var old=view.State.Selected!;var image=ReadImage(view,old,_=>applied=true);
            if(change=="Driver")await view.SelectAsync(2);
            else{api.Rows=[change switch{"Trip"=>old with{TripId=201,TripCode="TRIP-201"},"Context"=>old with{Context="DepotReturn"},_=>old with{ContextStartedAt=api.Clock.Now}}];await view.RefreshAsync();}
            Assert.True(api.ImageToken.IsCancellationRequested);
            var texts=Field<StackPanel>(view,"detail").Children.OfType<TextBlock>().Select(t=>t.Text).ToArray();
            if(fail)api.Image.SetException(new IOException("Late obsolete image failure"));else api.Image.SetResult([1,2]);await image;Assert.False(applied);
            Assert.Equal(texts,Field<StackPanel>(view,"detail").Children.OfType<TextBlock>().Select(t=>t.Text).ToArray());
        }finally{await view.StopAsync();}
    });
    [Theory][InlineData("Stop")][InlineData("Logout")][InlineData("Role")][InlineData("Disabled")]
    public void EvidenceIsCancelledOnModuleOrPermissionEnd(string end)=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture{Image=new(TaskCreationOptions.RunContinuationsAsynchronously)};var session=Session();var view=await EvidenceView(api,session);
        try{
            var applied=false;var image=ReadImage(view,view.State.Selected!,_=>applied=true);
            if(end=="Stop")await view.StopAsync();else{if(end=="Disabled")api.Enabled=false;else if(end=="Logout")session.Clear();else session.Update(new(1,"Staff fixture","Staff",false));await view.RefreshAsync();}
            Assert.True(api.ImageToken.IsCancellationRequested);Assert.Null(Field<CancellationTokenSource?>(view,"evidenceContext"));
            var count=Field<StackPanel>(view,"detail").Children.Count;api.Image.SetResult([1]);await image;Assert.False(applied);Assert.Equal(count,Field<StackPanel>(view,"detail").Children.Count);
        }finally{await view.StopAsync();}
    });
    [Fact]public void EvidenceFailureCanRetryWithoutClearingListOrRoute()=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture();var view=await EvidenceView(api,Session());
        try{
            var selected=Field<SimulationDetail>(view,"selectedDetail");var browser=Field<WebView2CompositionControl>(view,"browser");
            await ReadImage(view,view.State.Selected!,_=>Assert.Fail("Failed evidence must not be consumed"));
            Assert.Contains(Field<StackPanel>(view,"detail").Children.OfType<TextBlock>(),t=>t.Text.Contains("Bấm Xem / tải để thử lại"));
            api.Image=new(TaskCreationOptions.RunContinuationsAsynchronously);var applied=false;var retry=ReadImage(view,view.State.Selected!,_=>applied=true);api.Image.SetResult([4]);await retry;
            Assert.True(applied);Assert.Same(selected,Field<SimulationDetail>(view,"selectedDetail"));Assert.Same(browser,Field<WebView2CompositionControl>(view,"browser"));Assert.Equal(3,view.State.Drivers.Count);
        }finally{await view.StopAsync();}
    });
    [Fact]public void OlderDetailCannotReplaceNewTripForSameDriver()=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture();var view=await EvidenceView(api,Session());
        try{
            var old=api.Detail(1);var pending=new TaskCompletionSource<SimulationDetail>(TaskCreationOptions.RunContinuationsAsynchronously);api.Slow=pending;
            var refresh=view.RefreshAsync();api.Rows=[old.Driver with{TripId=201,TripCode="TRIP-201",Context="Assigned"}];
            view.State.Snapshot(await api.SnapshotAsync(default));api.Slow=null;await view.SelectAsync(1);
            pending.SetResult(old);await refresh;
            Assert.Equal(201,Field<SimulationDetail>(view,"selectedDetail").Driver.TripId);Assert.Null(Field<CancellationTokenSource?>(view,"selection"));
        }finally{await view.StopAsync();}
    });
    private static AuthenticationSession Session(){var s=new AuthenticationSession();s.Set(new(1,"Admin fixture","Admin","synthetic",DateTimeOffset.UtcNow.AddHours(1),null,null,false));return s;}
    private static MapTileOptions Tiles=>new("https://tiles.example.invalid/{z}/{x}/{y}.png","Logistics-test/1.0","Synthetic tiles only","https://example.invalid",18);
    [Fact]public void RapidSelectionCannotApplyOldDetailAndDisabledCapabilityStopsLifecycle()=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture{Slow=new(TaskCreationOptions.RunContinuationsAsynchronously)};var view=new SimulationMonitoringView(api,Session(),Tiles,null,api.Clock);
        typeof(SimulationMonitoringView).GetField("lifetime",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,new CancellationTokenSource());
        var first=view.SelectAsync(1);await view.SelectAsync(2);api.Slow.SetResult(api.Detail(1));await first;
        Assert.Equal(2,view.State.SelectedId);var selected=(SimulationDetail)typeof(SimulationMonitoringView).GetField("selectedDetail",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;Assert.Equal(2,selected.Driver.DriverId);
        api.Enabled=false;await view.RefreshAsync();Assert.Empty(view.State.Drivers);await view.StopAsync();
    });
    [Fact]public void DirectOpenWhenDisabledDoesNotStartMapAndReopenDoesNotDuplicateCapabilityRequests()=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture{Enabled=false};var view=new SimulationMonitoringView(api,Session(),Tiles);
        await view.StartAsync();Assert.Empty(view.State.Drivers);
        Assert.Null(typeof(SimulationMonitoringView).GetField("browser",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view));
        await view.StopAsync();await view.StartAsync();Assert.Equal(2,api.CapabilityCalls);await view.StopAsync();
    });
    [Fact]public void DetailFailureKeepsListAndRetryRestoresSelectedRoute()=>TripPlanningWorkflowTests.Sta(async()=>{
        var api=new Fixture{FailDetail=true};var view=new SimulationMonitoringView(api,Session(),Tiles);
        typeof(SimulationMonitoringView).GetField("lifetime",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,new CancellationTokenSource());
        view.State.Snapshot(await api.SnapshotAsync(default));await view.SelectAsync(1);Assert.Equal(3,view.State.Drivers.Count);
        Assert.Null(typeof(SimulationMonitoringView).GetField("selectedDetail",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view));
        api.FailDetail=false;await view.SelectAsync(1);var selected=(SimulationDetail)typeof(SimulationMonitoringView).GetField("selectedDetail",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
        Assert.NotNull(selected.Segment);Assert.Equal(1,view.State.SelectedId);await view.StopAsync();
    });

    [Fact]
    public void CompactListCardAndJourneyTimelineReplaceRawMonitoringDumps() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new Fixture();
        var view = new SimulationMonitoringView(api, Session(), Tiles, null, api.Clock);
        try
        {
            typeof(SimulationMonitoringView).GetField("lifetime", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(view, new CancellationTokenSource());
            view.State.Snapshot(await api.SnapshotAsync(default));
            await view.SelectAsync(1);

            var driverList = Field<ListBox>(view, "drivers");
            Assert.Equal(3, driverList.Items.Count);
            var firstItem = Assert.IsType<ListBoxItem>(driverList.Items[0]);
            var card = Assert.IsType<Border>(firstItem.Content);
            var cardText = string.Join(" ", AllTexts(card));
            Assert.Contains("Tài xế kiểm thử 1", cardText);
            Assert.Contains("TRIP-101", cardText);
            Assert.Contains("Mới", cardText);

            var detailPanel = Field<StackPanel>(view, "detail");
            var detailText = string.Join("\n", AllTexts(detailPanel));
            Assert.Contains("Tiến trình hành trình", detailText);
            Assert.Contains("Khởi hành", detailText);
            Assert.Contains("Điểm lấy kiểm thử", detailText);
            Assert.Contains("Điểm giao kiểm thử", detailText);
            Assert.Contains("Đang thực hiện", detailText);
            Assert.DoesNotContain("InProgress", detailText);
            Assert.DoesNotContain("Backend nhận", detailText);
            Assert.DoesNotContain("Hàng hóa — mỗi lô một lần", detailText);

            var openButton = AllButtons(detailPanel).SingleOrDefault(b => b.Content as string == "Mở chi tiết chuyến");
            Assert.NotNull(openButton);
        }
        finally
        {
            await view.StopAsync();
        }
    });

    private static IEnumerable<string> AllTexts(DependencyObject root)
    {
        if (root is TextBlock tb && !string.IsNullOrEmpty(tb.Text))
        {
            yield return tb.Text;
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                foreach (var text in AllTexts(dep))
                {
                    yield return text;
                }
            }
        }
    }

    private static IEnumerable<Button> AllButtons(DependencyObject root)
    {
        if (root is Button button)
        {
            yield return button;
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                foreach (var nested in AllButtons(dep))
                {
                    yield return nested;
                }
            }
        }
    }
}
