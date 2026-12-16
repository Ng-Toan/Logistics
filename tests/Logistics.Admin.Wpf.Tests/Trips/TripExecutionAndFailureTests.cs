using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

public sealed class TripExecutionPanelTests
{
    [Fact]
    public void HistoricalDepotSourcePanelDisplaysBackendReasonWithoutReturnActions()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        const string reason="Chuyến cũ này không còn là nguồn bắt đầu về Kho. Hãy tải lại công việc hiện hành.";
        var api=new Client {DepotView=true,ReturnBlock=reason};
        var type=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.TripExecutionPanel")!;
        var panel=(UserControl)Activator.CreateInstance(type,BindingFlags.Public|BindingFlags.Instance,null,[api,31L,false,(Func<bool>)(()=>false)],null)!;
        var window=new Window {Content=panel,Width=900,Height=650};window.Show();
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Contains(reason,string.Join("\n",Descendants<TextBlock>(panel).Select(x=>x.Text)));
            Assert.DoesNotContain(Descendants<Button>(panel),x=>Equals(x.Content,"Bắt đầu về Kho")||Equals(x.Content,"Đã về Kho"));
        }
        finally {window.Close();((IDisposable)panel).Dispose();}
    });
    [Fact]
    public void DepotReturnPanelSeparatesEstimatedAndActualTimesAndRendersRealControls()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Client { DepotView=true };
        var type=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.TripExecutionPanel")!;
        var panel=(UserControl)Activator.CreateInstance(type,BindingFlags.Public|BindingFlags.Instance,null,[api,31L,false,(Func<bool>)(()=>false)],null)!;
        var window=new Window { Content=panel,Width=1000,Height=650,Background=Brushes.White,Title="LOG-31 · Depot return · Synthetic fixture" };
        window.Show();
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var text=string.Join("\n",Descendants<TextBlock>(panel).Select(t=>t.Text));
            Assert.Contains("Về Kho",text);
            string Value(string label)
            {
                var caption=Descendants<TextBlock>(panel).Single(t=>t.Text==label);var row=Grid.GetRow(caption);var grid=Assert.IsType<Grid>(caption.Parent);
                return grid.Children.OfType<TextBlock>().Single(t=>Grid.GetRow(t)==row&&Grid.GetColumn(t)==1).Text;
            }
            Assert.Equal("27/11/2026 09:40:00",Value("Dự kiến tới"));Assert.Equal("—",Value("Đã về thực tế"));
            Assert.DoesNotContain(Descendants<Button>(panel),b=>Equals(b.Content,"Xác nhận lượng kho thực nhận"));
        }
        finally {window.Close();((IDisposable)panel).Dispose();}
    });
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WarehouseConfirmationUsesActualQuantityAndKeepsStaffReadOnly(bool admin)
    {
        Exception? error=null;
        var thread=new Thread(()=>
        {
            try
            {
                var api=new Client();
                var type=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.TripExecutionPanel")!;
                var panel=(UserControl)Activator.CreateInstance(type,BindingFlags.Public|BindingFlags.Instance,null,[api,31L,admin,(Func<bool>)(()=>true)],null)!;
                var window=new Window{Content=panel};window.Show();
                try
                {
                    Assert.Equal(1,api.Reads);
                    var confirm=Descendants<Button>(panel).SingleOrDefault(b=>Equals(b.Content,"Xác nhận lượng kho thực nhận"));
                    if(!admin){Assert.Null(confirm);Assert.Equal(0,api.Confirms);return;}
                    Assert.NotNull(confirm);
                    var input=Descendants<TextBox>(panel).Single();input.Text="19";confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(0,api.Confirms);
                    input.Text="20";confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(1,api.Confirms);
                    Assert.Equal(20,api.Input!.Items.Single().Quantity);Assert.NotEqual(Guid.Empty,api.Input.CommandId);
                    Assert.DoesNotContain(Descendants<Button>(panel),b=>Equals(b.Content,"Xác nhận lượng kho thực nhận"));
                }
                finally{window.Close();((IDisposable)panel).Dispose();}
            }
            catch(Exception ex){error=ex;}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if(error!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T:DependencyObject
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){var child=VisualTreeHelper.GetChild(root,i);if(child is T item)yield return item;foreach(var sub in Descendants<T>(child))yield return sub;}
    }
    private sealed class Client:ITripApiClient
    {
        public bool DepotView;
        public string? ReturnBlock;
        public int Reads,Confirms;public HandoverInput? Input;
        private static ExecutionProgress Progress(bool confirmed=false)=>new(31,"TRIP-000031","Fixture","AwaitingReconciliation",3,null,null,
            DateTimeOffset.UtcNow.AddHours(-2),DateTimeOffset.UtcNow.AddHours(-1),DateTimeOffset.UtcNow,[],
            new(1,confirmed?"Confirmed":"HandedOver","Synthetic company",10,106,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,confirmed?DateTimeOffset.UtcNow:null,[new(1,20,0,"undelivered")],[]),"Synthetic company",10,106,"fixture",false,false,null);
        public Task<ExecutionProgress> ExecutionAsync(long id,CancellationToken token=default){Reads++;return Task.FromResult(DepotView ? Progress() with {
            DepartedAt=DateTimeOffset.Parse("2026-11-27T08:00:00+07:00"),CustomerCompletedAt=DateTimeOffset.Parse("2026-11-27T08:40:00+07:00"),WorkCompletedAt=DateTimeOffset.Parse("2026-11-27T08:50:00+07:00"),
            Handover=null,DepotReturn=ReturnBlock is not null ? new("Synthetic depot",null,null,null,false,false,ReturnBlock) : new("502 Đ. Tô Ngọc Vân, Tam Bình, Hồ Chí Minh, Việt Nam.",
                DateTimeOffset.Parse("2026-11-27T09:00:00+07:00"),DateTimeOffset.Parse("2026-11-27T09:40:00+07:00"),null,false,true,null)
        } : Progress());}
        public Task<ExecutionProgress> ConfirmHandoverAsync(long id,HandoverInput input,CancellationToken token=default){Confirms++;Input=input;return Task.FromResult(Progress(true));}
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> GetAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id,UpdateTripTimeRequest input,CancellationToken token=default)=>throw new NotSupportedException();
    }
}

public sealed class TripFailureTests
{
    [Fact]
    public void ResizedUncollectedRequiresExplicitStockReconfirmationBeforeReady()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi();var source=api.Sources[0] with{SourceKind="Uncollected",PickupStopId=10};
        api.Sources=[source];api.Saved=new(23,"REQ-000023","Draft",8,[new(source.ItemId,source.RowVersion,3,3,SourceKind:"Uncollected")]){OriginalStockConfirmed=false};
        var window=new RedeliveryRecordWindow(api,api.Saved,()=>Task.CompletedTask);window.Show();
        try
        {
            await RedeliveryWorkflowTests.Idle();
            RedeliveryWorkflowTests.Click(window,"Kiểm tra và xác nhận sẵn sàng");await RedeliveryWorkflowTests.Idle();Assert.Null(api.LastReady);
            var stock=RedeliveryWorkflowTests.All<CheckBox>(window).Single(c=>c.Content?.ToString()?.Contains("xác minh lại tồn")==true);
            stock.IsChecked=true;
            RedeliveryWorkflowTests.Click(window,"Kiểm tra và xác nhận sẵn sàng");await RedeliveryWorkflowTests.Idle();
            Assert.True(api.LastReady!.ConfirmOriginalStock);Assert.Equal(8,api.LastReady.RowVersion);Assert.Equal("ReadyForDispatch",api.Saved.Status);
        }
        finally{window.Close();}
    });
    private sealed class Api : ITripApiClient
    {
        public TripFailureCheck Check=new(31,7,"InProgress",null,null,null,[new(9,DateTimeOffset.UtcNow,"Cannot continue fixture","CANNOT_CONTINUE")],[]);
        public FailTripCommand? Command;public int Writes;public bool Reject;
        public Task<TripFailureCheck> FailureCheckAsync(long id,CancellationToken token=default)=>Task.FromResult(Check);
        public Task<TripFailureCheck> FailAsync(long id,FailTripCommand input,CancellationToken token=default)
        {
            Writes++;Command=input;
            if(Reject)throw new AuthenticationApiException("Phiên bản đã thay đổi.",System.Net.HttpStatusCode.Conflict);
            return Task.FromResult(Check=Check with{Status="Failed",FailedAt=DateTimeOffset.UtcNow,FailedByAccountId=1,FailureIncidentId=input.IncidentId});
        }
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> GetAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id,UpdateTripTimeRequest input,CancellationToken token=default)=>throw new NotSupportedException();
    }
    [Theory][InlineData(false)][InlineData(true)]
    public void AdminFailureUsesExactReportAndVersionAndRequiresConfirmation(bool confirm)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Api();var opened=0L;var changed=0;
        var panel=new TripFailurePanel(api,31,id=>opened=id,()=>{changed++;return Task.CompletedTask;},()=>confirm);
        var window=new Window{Content=panel};window.Show();
        try
        {
            await RedeliveryWorkflowTests.Idle();
            var buttons=RedeliveryWorkflowTests.All<Button>(panel).ToArray();
            buttons.Single(b=>Equals(b.Content,"Mở chi tiết sự cố #9")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(9,opened);
            buttons.Single(b=>Equals(b.Content,"Kết thúc chuyến thất bại")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await RedeliveryWorkflowTests.Idle();
            Assert.Equal(confirm?1:0,api.Writes);Assert.Equal(confirm?1:0,changed);
            if(confirm){Assert.Equal(7,api.Command!.RowVersion);Assert.Equal(9,api.Command.IncidentId);Assert.NotEqual(Guid.Empty,api.Command.CommandId);
                Assert.DoesNotContain(RedeliveryWorkflowTests.All<Button>(panel),b=>Equals(b.Content,"Kết thúc chuyến thất bại"));}
        }
        finally{window.Close();panel.Dispose();}
    });
    [Fact]
    public void FailureConflictRequiresReloadWithoutAutomaticVersionRetry()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Api{Reject=true};var panel=new TripFailurePanel(api,31,confirm:()=>true);var window=new Window{Content=panel};window.Show();
        try
        {
            await RedeliveryWorkflowTests.Idle();
            RedeliveryWorkflowTests.All<Button>(panel).Single(b=>Equals(b.Content,"Kết thúc chuyến thất bại")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await RedeliveryWorkflowTests.Idle();Assert.Equal(1,api.Writes);
            Assert.DoesNotContain(RedeliveryWorkflowTests.All<Button>(panel),b=>Equals(b.Content,"Kết thúc chuyến thất bại"));
            Assert.Contains(RedeliveryWorkflowTests.All<TextBlock>(panel),t=>t.Text.Contains("Tải lại để xác minh"));
        }
        finally{window.Close();panel.Dispose();}
    });
    [Fact]
    public void FailedTripAndOriginalSourceHaveSeparateLabels()
    {
        Assert.Equal("Giao thất bại",TripPresentation.Status("Failed"));
        var source=new WarehouseSource(1,1,1,"T1",1,"R1","Fixture","C1","Cargo","box",5,5,0,0,"Confirmed","Delivery",[])
            {SourceKind="Uncollected",PickupAddress="Original pickup",PickupStopId=2};
        Assert.Contains("tại nguồn gốc",RedeliveryPresentation.State(source));
        Assert.NotNull(RedeliveryPresentation.SelectionReason([source,source with{SourceKind="WarehouseReturn"}]));
    }
}

public sealed class Log39Dec13UiTests
{
    [Fact]
    public void HistoricalRecordSearchIncludesBothTripsAndCombinesTrimmedKeywordsWithStatus()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi{Records=[
            new(23,"REQ-000023","Customer Alpha","Completed",3,"PARENT-000003",1,"ROOT-000001",12,"TRIP-000012","Completed"){SourceTripId=11,SourceTripCode="TRIP-000011"},
            new(24,"REQ-000024","Customer Beta","Cancelled",4,"PARENT-000004",2,"ROOT-000002",null,null,null){SourceTripCode=null}]};
        var panel=new RedeliveryRecordsPanel(api,(_,_)=>{});var window=new Window{Content=panel};window.Show();
        try
        {
            await RedeliveryWorkflowTests.Idle();
            var grid=RedeliveryWorkflowTests.All<DataGrid>(panel).Single();
            var search=RedeliveryWorkflowTests.All<TextBox>(panel).Single();
            var status=RedeliveryWorkflowTests.All<ComboBox>(panel).Single();
            void Expect(params long[] ids)=>Assert.Equal(ids,grid.Items.Cast<RedeliveryRecord>().Select(r=>r.RequestId).ToArray());

            Expect(23,24);
            foreach(var keyword in new[]{"TRIP-000011","TRIP-000012","  trip-000011  ","REQ-000023","ROOT-000001","PARENT-000003","customer alpha"})
            {
                search.Text=keyword;Expect(23);
            }
            search.Text="no matching record";Expect();
            search.Text="REQ-000024";Expect(24); // A null source trip remains searchable without throwing.
            search.Text="Customer";status.SelectedValue="Completed";Expect(23);
            status.SelectedValue="Cancelled";Expect(24);
            search.Text="TRIP-000011";Expect();
            search.Text=" \t ";Expect(24);
            search.Text="";Expect(24);
            status.SelectedIndex=0;search.Text="   ";Expect(23,24);
        }
        finally{window.Close();}
    });

    [Theory][InlineData(false)][InlineData(true)]
    public void AdminUnknownOrStaleOutcomeRequiresBackendReadBeforeAnotherWrite(bool lost)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var cargo=new ExecutionCargo(1,"LOT","Goods","unit",10,10,10,10,7,7,null,null,null);
        var stop=new ExecutionStop(1,"Pickup","Completed","Pickup","Name","0901234567",10,106,null,null,null,false,[cargo],[]);
        var p=new ExecutionProgress(31,"TRIP-31","Customer","Failed",7,null,null,DateTimeOffset.UtcNow,null,null,[stop],
            new(12,"Pending","Depot",10,106,DateTimeOffset.UtcNow,null,null,[],[new(1,"receipt.png","image/png",1,"hash")]){RecordedReason="Real reason"},"Depot",10,106,"Synthetic",false,false,null);
        var reads=0;var writes=0;var api=new RedeliveryFixtureApi{ReadExecution=_=>{reads++;return Task.FromResult(p);}};
        api.AdminRecord=(_,input,_)=>
        {
            writes++;Assert.Equal(7,input.RowVersion);p=p with{RowVersion=8};
            if(lost){p=p with{Handover=p.Handover! with{Status="HandedOver"}};throw new System.IO.IOException("Lost response");}
            throw new Logistics.Admin.Wpf.Services.AuthenticationApiException("Stale version",System.Net.HttpStatusCode.Conflict);
        };
        var panel=new TripExecutionPanel(api,31,true){ConfirmAdminRecording=()=>true};var window=new Window{Content=panel};window.Show();
        try
        {
            await RedeliveryWorkflowTests.Idle();var record=RedeliveryWorkflowTests.Button(panel,"Xác nhận ghi nhận bàn giao thay tài xế");
            record.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await RedeliveryWorkflowTests.Idle();record.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1,writes);Assert.False(record.IsEnabled);Assert.Equal(1,reads);
            RedeliveryWorkflowTests.Click(panel,"Tải lại kết quả thực hiện");await RedeliveryWorkflowTests.Idle();Assert.Equal(2,reads);Assert.Equal(1,writes);
            if(lost)Assert.DoesNotContain(RedeliveryWorkflowTests.All<Button>(panel),b=>Equals(b.Content,"Xác nhận ghi nhận bàn giao thay tài xế"));
        }
        finally{window.Close();panel.Dispose();}
    });
    [Fact]
    public void HistoricalRecordsRemainSearchableWithoutAvailableSources()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new RedeliveryFixtureApi{Sources=[],Saved=new(23,"REQ-23","Cancelled",2),Records=[new(23,"REQ-23","Customer","Cancelled",11,"REQ-11",1,"ROOT-1",null,null,null),new(24,"REQ-24","Customer","Completed",12,"REQ-12",1,"ROOT-1",31,"TRIP-31","Completed")]};
        RedeliverySaved? opened=null;RedeliveryRecord? context=null;
        var panel=new RedeliveryRecordsPanel(api,(saved,record)=>{opened=saved;context=record;});var window=new Window{Content=panel};window.Show();
        try
        {
            await RedeliveryWorkflowTests.Idle();var grid=RedeliveryWorkflowTests.All<DataGrid>(panel).Single();Assert.Equal(2,grid.Items.Count);
            var search=RedeliveryWorkflowTests.All<TextBox>(panel).Single();search.Text="REQ-23";Assert.Single(grid.Items);grid.SelectedIndex=0;
            RedeliveryWorkflowTests.Click(panel,"Mở hồ sơ giao bổ sung");await RedeliveryWorkflowTests.Idle();
            Assert.Equal(23,opened!.RequestId);Assert.Equal("Cancelled",opened.Status);Assert.Equal(1,context!.RootRequestId);Assert.Equal(11,context.ParentRequestId);
            search.Text="ROOT-1";Assert.Equal(2,grid.Items.Count);
        }
        finally{window.Close();}
    });

    [Fact]
    public void AdminReceiptUsesExplicitReasonPhotosAndOnePendingWriteWithoutDriverCompletion()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var cargo=new ExecutionCargo(1,"LOT","Goods","unit",10,10,10,10,7,7,null,null,null);
        var stop=new ExecutionStop(1,"Pickup","Completed","Pickup","Name","0901234567",10,106,null,null,null,false,[cargo],[]);
        var p=new ExecutionProgress(31,"TRIP-31","Customer","Failed",7,null,null,DateTimeOffset.UtcNow,null,null,[stop],null,"Depot",10,106,"Synthetic",false,false,null){PerformedDriverName="Historical driver",FailureIncidentId=9};
        var api=new RedeliveryFixtureApi{ReadExecution=_=>Task.FromResult(p)};var writes=0;var photos=0;
        var final=new TaskCompletionSource<ExecutionProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.AdminRecord=(prepare,input,_)=>
        {
            writes++;Assert.Equal(p.RowVersion,input.RowVersion);Assert.Equal("Real receipt reason",input.Reason);Assert.Equal(3,Assert.Single(input.Items).Quantity);
            if(!prepare)return final.Task;
            p=p with{RowVersion=8,Handover=new(12,"Pending","Depot",10,106,DateTimeOffset.UtcNow,null,null,[],[]){RecordedSource="ADMIN",RecordedReason=input.Reason,RecordedByName="Admin fixture"}};return Task.FromResult(p);
        };
        api.AdminUpload=_=>{photos++;var file=new ExecutionFile(1,"receipt.png","image/png",3,"hash");p=p with{Handover=p.Handover! with{Evidence=[file]}};return Task.FromResult(file);};
        var panel=new TripExecutionPanel(api,31,true){ConfirmAdminRecording=()=>true,AdminEvidencePicker=()=>Task.FromResult<(string,string,byte[])?>( ("receipt.png","image/png",[1,2,3]) )};
        var window=new Window{Content=panel};window.Show();
        try
        {
            await RedeliveryWorkflowTests.Idle();RedeliveryWorkflowTests.All<TextBox>(panel).Single(t=>t.AcceptsReturn).Text="Real receipt reason";
            RedeliveryWorkflowTests.Click(panel,"Chuẩn bị hồ sơ nhận hàng");await RedeliveryWorkflowTests.Idle();Assert.Equal(1,writes);
            Assert.False(RedeliveryWorkflowTests.Button(panel,"Xác nhận ghi nhận bàn giao thay tài xế").IsEnabled);
            RedeliveryWorkflowTests.Click(panel,"Tải ảnh nhận hàng thực tế");await RedeliveryWorkflowTests.Idle();Assert.Equal(1,photos);
            var button=RedeliveryWorkflowTests.Button(panel,"Xác nhận ghi nhận bàn giao thay tài xế");button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(2,writes);Assert.False(button.IsEnabled);
            p=p with{RowVersion=9,Handover=p.Handover! with{Status="HandedOver",HandedOverAt=DateTimeOffset.UtcNow,RecordedAt=DateTimeOffset.UtcNow,Items=[new(1,3,3,"Real receipt reason")]}};
            final.SetResult(p);await RedeliveryWorkflowTests.Idle();Assert.Null(p.WorkCompletedAt);Assert.Equal("Failed",p.Status);
            Assert.DoesNotContain(RedeliveryWorkflowTests.All<Button>(panel),b=>Equals(b.Content,"Xác nhận ghi nhận bàn giao thay tài xế"));
            Assert.Contains(RedeliveryWorkflowTests.All<TextBlock>(panel),b=>b.Text.Contains("Admin fixture")&&b.Text.Contains("không xác nhận tài xế"));
        }
        finally{window.Close();panel.Dispose();}
    });
}
