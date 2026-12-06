using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.TransportRequests;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

public sealed class FulfillmentWorkflowTests
{
    private static RequestFulfillment Partial()=>new(){RequestId=2,RequestStatus="READY_FOR_DISPATCH",RootRequestId=1,RootRequestCode="REQ-ROOT",RootStatus="IN_PROGRESS",RootStarted=true,
        RootLines=[new(1,"LOT-1","Bao hàng","bao",10,10,7,7,3,3,0,0,0,0,0,0,3,3)],ScopeLines=[new(2,"LOT-1","Bao hàng","bao",3,3,0,0,3,3,0,0,0,0,0,0,3,3)],
        Executions=[new(1,"REQ-ROOT","IN_PROGRESS",false,10,"TRIP-01","COMPLETED","Partial",true,true),new(2,"REQ-SUPPLEMENT","READY_FOR_DISPATCH",true,20,"TRIP-02","ASSIGNED","Unknown",false,false)]};
    [Theory][InlineData(false,false,"READY_FOR_DISPATCH",false,"NotStarted")][InlineData(true,false,"IN_PROGRESS",true,"AwaitingOperationalCompletion")]
    [InlineData(true,true,"COMPLETED",true,"Completed")][InlineData(false,true,"COMPLETED",true,"NeedsReview")]
    public void CompletionLabelRequiresGoodsOperationalEvidenceAndStoredState(bool goods,bool ops,string status,bool started,string expected)
    {
        var p=Partial() with{RootRequestId=2,RootStatus=status,RootObligationsComplete=goods,RootTripsCompleted=ops,RootStarted=started,CurrentContractActive=true};
        Assert.Equal(expected,p.ProgressCode);Assert.Equal(expected=="Completed",p.CanAssessFinalCollection);
    }
    [Fact] public void NativePanelUsesOriginalTenAndNavigatesToCorrectRootAndSupplement()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var requests=new List<long>();var trips=new List<long>();var panel=new FulfillmentPanel{Progress=Partial(),RequestNavigation=requests.Add,TripNavigation=trips.Add};
        var window=new Window{Content=panel,Width=1200,Height=750};window.Show();await Idle();
        try
        {
            Assert.Contains(All<TextBlock>(panel),t=>t.Text.Contains("Thuộc yêu cầu gốc REQ-ROOT"));Assert.Contains(All<TextBlock>(panel),t=>t.Text.Contains("Giao một phần"));
            var grid=All<DataGrid>(panel).Single();var item=grid.Items[0];Assert.Contains("10 bao",item.GetType().GetProperty("Obligation")!.GetValue(item)!.ToString());
            Assert.DoesNotContain(All<Button>(panel),b=>b.Content?.ToString()?.StartsWith("Mở chuyến ")==true);
            Click(panel,"Mở yêu cầu gốc REQ-ROOT");Assert.Equal(new long[]{1},requests);
            All<Button>(panel).Where(b=>Equals(b.Content,"Mở hồ sơ")).Last().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));Assert.Equal(2,requests.Last());
            panel.AllowTripNavigation=true;Click(panel,"Mở chuyến TRIP-02");Assert.Equal(new long[]{20},trips);
            panel.Progress=Partial() with{Issues=["WarehouseSourceNeedsReview"]};Assert.Contains(All<TextBlock>(panel),t=>t.Text.Contains("Nguồn Kho"));
            Assert.Equal("Đang thực hiện",FulfillmentPresentation.Label(panel.Progress));
        }
        finally{window.Close();}
    });
    [Fact] public void NativePanelRefreshKeepsFirstTripPartialWhenSupplementCompletes()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var panel=new FulfillmentPanel{Progress=Partial()};var window=new Window{Content=panel};window.Show();await Idle();
        try
        {
            panel.Progress=Partial() with{RootStatus="COMPLETED",RootObligationsComplete=true,RootTripsCompleted=true,RequestStatus="COMPLETED",ScopeObligationsComplete=true,ScopeTripsCompleted=true,
                RootLines=[new(1,"LOT-1","Bao hàng","bao",10,10,10,10,0,0,0,0,0,0,0,0,0,0)],Executions=[Partial().Executions[0],Partial().Executions[1] with{TripStatus="COMPLETED",DeliveryOutcome="Full",OperationallyCompleted=true}]};
            await Idle();Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Đã hoàn thành vận chuyển");
            Assert.Contains(All<TextBlock>(panel),t=>t.Text.Contains("TRIP-01")&&t.Text.Contains("Giao một phần"));Assert.Contains(All<TextBlock>(panel),t=>t.Text.Contains("TRIP-02")&&t.Text.Contains("Giao đủ"));
        }
        finally{window.Close();}
    });
    [Fact] public void ContractViewRefreshShowsProgressSeparatelyFromActiveAndDoesNotTreatDepositAsReceived()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Contracts();var vm=new ContractListViewModel(api);var view=new ContractView(vm);var window=new Window{Content=view,Width=1280,Height=800};window.Show();await Idle();
        try
        {
            await vm.LoadAsync();var grid=All<DataGrid>(view).Single();Assert.Contains(grid.Columns,c=>Equals(c.Header,"Tiến độ thực hiện"));Assert.Equal("ACTIVE",vm.Items.Single(c=>c.IsCurrent).Status);
            Assert.Contains(grid.Columns,c=>Equals(c.Header,"Bản hiện hành"));
            Assert.Equal("SUPERSEDED",vm.Items.Single(c=>!c.IsCurrent).Status);
            var converter=new FulfillmentProgressConverter();Assert.Equal("Đang thực hiện · Còn hàng chưa giao",converter.Convert(vm.Items.Single(c=>c.IsCurrent).Fulfillment!,typeof(string),null!,CultureInfo.InvariantCulture));
            var editor=new ContractEditorViewModel(api);await editor.LoadAsync(1);Assert.Contains("0 VND",editor.ReceivedSummary);Assert.Equal(30,editor.Detail!.Contract.Deposit);Assert.Equal(70,editor.Detail.Contract.Remaining);
            api.Value=api.Value with{Contract=api.Value.Contract with{ValidPaidAmount=80}};await editor.LoadAsync(1);
            Assert.Contains("Còn phải thu theo thực thu: 20 VND",editor.ReceivedSummary);
            api.Value=api.Value with{Contract=api.Value.Contract with{Fulfillment=Partial() with{RequestId=1,RootStatus="READY_FOR_DISPATCH",RootObligationsComplete=true,RootTripsCompleted=true,CurrentContractId=1,CurrentContractActive=true}}};
            await vm.LoadAsync();await editor.LoadAsync(1);
            Assert.All(vm.Items,c=>Assert.Equal("Chưa xác định được tiến độ",converter.Convert(c.Fulfillment!,typeof(string),null!,CultureInfo.InvariantCulture)));
            Assert.All(vm.Items,c=>Assert.False(c.CanAssessFinalCollection));
            var warning=FulfillmentPresentation.Warning(editor.Detail!.Contract.Fulfillment);
            Assert.Contains("nâng cấp dữ liệu theo lô",warning);Assert.DoesNotContain("cần Admin đối chiếu",warning);
            api.Value=api.Value with{Contract=api.Value.Contract with{Fulfillment=Partial() with{RequestId=1,RootStatus="COMPLETED",RootObligationsComplete=true,RootTripsCompleted=true,CurrentContractId=1,CurrentContractActive=true}}};
            await vm.LoadAsync();Assert.Equal("ACTIVE",vm.Items.Single(c=>c.IsCurrent).Status);Assert.Equal("SUPERSEDED",vm.Items.Single(c=>!c.IsCurrent).Status);
            Assert.All(vm.Items,c=>Assert.Equal("Đã hoàn thành vận chuyển",converter.Convert(c.Fulfillment!,typeof(string),null!,CultureInfo.InvariantCulture)));
            Assert.All(vm.Items,c=>Assert.Empty(FulfillmentPresentation.Warning(c.Fulfillment)));
            Assert.True(vm.Items.Single(c=>c.IsCurrent).CanAssessFinalCollection);Assert.False(vm.Items.Single(c=>!c.IsCurrent).CanAssessFinalCollection);
            Assert.Equal(0,api.Writes);
        }
        finally{window.Close();}
    });
    private sealed class Contracts:IContractApiClient
    {
        public ContractDetail Value=new(new(1,"CON-1",1,"REQ-ROOT",1,"QUO-1","Khách hàng",1,"ACTIVE",100,30,70,1,true,DateTimeOffset.UtcNow,null,null){Fulfillment=Partial(),ValidPaidAmount=0},null,new(),[],"RESOLVED",null);
        public int Writes;
        public Task<ContractPage> ListAsync(string? search,int page,string? status=null)=>Task.FromResult(new ContractPage([Value.Contract with{Version=2},Value.Contract with{Id=2,Number="CON-OLD",Status="SUPERSEDED",Version=1,IsCurrent=false}],2,page,25));
        public Task<ContractDetail> ReadAsync(long id)=>Task.FromResult(Value);
        public Task<ContractEvidenceLimits> LimitsAsync()=>Task.FromResult(new ContractEvidenceLimits(10,5_000_000,10_000_000));
        public Task<ContractDetail> WriteAsync(long? id,string action,object input,string key){Writes++;return Task.FromResult(Value);}
        public Task<ContractDetail> UploadAsync(long id,long version,string name,string type,byte[] bytes,string key)=>WriteAsync(id,"upload",bytes,key);
        public Task<byte[]> DownloadAsync(long id,long file)=>Task.FromResult(Array.Empty<byte>());
        public Task<string> DepositAsync(long id)=>Task.FromResult("{}");
        public Task<string> CheckDepositAsync(long id)=>Task.FromResult("{}");
    }
}
