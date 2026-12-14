using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.TransportRequests;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class RequestReviewUiTests
{
    [Fact]
    public void DispatchedRequestUsesOneStatusAndKeepsEvidenceNavigation()=>Sta(async()=>
    {
        var progress=new RequestFulfillment{RequestId=71,RootRequestId=71,RootRequestCode="REQ-71",RootStatus="DISPATCHED",RequestStatus="DISPATCHED",RootDispatched=true};
        var data=Detail(status:"Dispatched");var api=new Api{Current=data with{Request=data.Request with{Fulfillment=progress}}};
        var vm=new TransportRequestListViewModel(api);var view=new RequestView(vm);var owner=new Window{Content=view};
        var detailVm=new TransportRequestDetailViewModel(api);var detail=new TransportRequestDetailWindow(71,detailVm);
        owner.Show();detail.Show();
        try
        {
            await vm.LoadAsync();await detailVm.LoadAsync(71);
            Assert.Contains(vm.StatusOptions,o=>o.Code=="Dispatched"&&o.Label=="Đã điều phối");
            Assert.Equal("Đã điều phối",vm.RequestItems.Single().StatusText);
            Assert.DoesNotContain(All<DataGrid>(view).SelectMany(g=>g.Columns),c=>Equals(c.Header,"Tiến độ hồ sơ gốc"));
            Assert.DoesNotContain(All<TabItem>(detail),t=>Equals(t.Header,"Tiến độ dịch vụ gốc"));
            Assert.DoesNotContain(All<Expander>(detail),e=>Equals(e.Header,"Nghĩa vụ và các lần thực hiện"));
            Assert.Contains(All<TextBlock>(detail),t=>t.Text=="Nghĩa vụ và các lần thực hiện");await Idle();
            var panel=All<FulfillmentPanel>(detail).Single();Assert.False(panel.ShowProgress);
            Capture(owner,"request-dispatched-list");Capture(detail,"request-dispatched-detail");
            Assert.Contains(All<TextBlock>(panel),t=>t.Text=="Đang xem yêu cầu gốc REQ-71");
            Assert.DoesNotContain(All<Button>(panel),b=>Equals(b.Content,"Mở yêu cầu gốc REQ-71"));
            Assert.DoesNotContain(All<TextBlock>(panel),t=>t.Text=="Đã điều phối");
            api.Current=api.Current with{Request=api.Current.Request with{Status="InProgress"}};
            await vm.LoadAsync();await detailVm.LoadAsync(71);Assert.Equal("Đang thực hiện",vm.RequestItems.Single().StatusText);
        }
        finally{detail.Close();owner.Close();}
    });
    [Theory]
    [InlineData(false,false,false,"Chưa thực hiện")]
    [InlineData(false,true,false,"Đã điều phối")]
    [InlineData(false,true,true,"Đã điều phối")]
    [InlineData(true,true,true,"Đang thực hiện")]
    public void ContractExecutionProgressIsIndependentOfWarnings(bool started,bool dispatched,bool warn,string label)
    {
        var p=new RequestFulfillment{RootRequestId=1,RootStarted=started,RootDispatched=dispatched,
            RootStatus=started?"IN_PROGRESS":dispatched?"DISPATCHED":"READY_FOR_DISPATCH",Issues=warn?["OperationalHistoryNeedsReview"]:[]};
        Assert.Equal(label,FulfillmentPresentation.Label(p));
        Assert.Equal(warn,!string.IsNullOrWhiteSpace(FulfillmentPresentation.Warning(p)));
        Assert.False(p.CanAssessFinalCollection);
    }
    [Fact]
    public void ProvenTransportCompletionWithOldStoredStatusWaitsForUpgradeBeforeOfficialCompletion()
    {
        var p=new RequestFulfillment{RootRequestId=1,RootStatus="IN_PROGRESS",RootStarted=true,RootObligationsComplete=true,RootTripsCompleted=true,CurrentContractActive=true};
        Assert.Equal("Chưa xác định được tiến độ",FulfillmentPresentation.Label(p));
        Assert.Contains("Trạng thái lịch sử",FulfillmentPresentation.Warning(p));
        Assert.False(p.CanAssessFinalCollection); // Stored root must be reconciled before payment.
        var upgraded=p with{RootStatus="COMPLETED"};Assert.Equal("Đã hoàn thành vận chuyển",FulfillmentPresentation.Label(upgraded));
        Assert.Empty(FulfillmentPresentation.Warning(upgraded));Assert.True(upgraded.CanAssessFinalCollection);
    }
    [Theory]
    [InlineData("IN_PROGRESS")][InlineData("COMPLETED")]
    public void MissingStartEvidenceDoesNotInventHistoricalProgress(string status)
    {
        var p=new RequestFulfillment{RootRequestId=1,RootStatus=status};
        Assert.Equal("Chưa xác định được tiến độ",FulfillmentPresentation.Label(p));
        Assert.NotEmpty(FulfillmentPresentation.Warning(p));Assert.False(p.CanAssessFinalCollection);
    }
}
