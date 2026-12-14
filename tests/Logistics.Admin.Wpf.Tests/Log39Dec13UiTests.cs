using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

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
