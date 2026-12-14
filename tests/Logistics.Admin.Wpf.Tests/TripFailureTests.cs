using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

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
