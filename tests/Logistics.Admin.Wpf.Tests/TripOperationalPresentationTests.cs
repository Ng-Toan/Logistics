using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Trips;
namespace Logistics.Admin.Wpf.Tests;
public sealed class TripOperationalPresentationTests
{
    private static TripSummaryResponse Row=>new(1,"TRIP-000001",2,"REQ-000002","Fixture","Completed",DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddHours(1),4,1,1);
    [Fact]public void CompletedPartialTripShowsPerformerWithoutInventingCurrentAssignment()
    {
        var source=Row with{PerformedDriverName="Driver who performed",DeliveryOutcome="Partial",WorkCompletedAt=DateTimeOffset.UtcNow,HasAssignmentHistory=true};
        var row=new TripListRow(source);Assert.Equal("Driver who performed",row.Driver);Assert.Null(row.Source.CurrentDriverId);Assert.Equal("Đã hoàn thành",row.Status);Assert.Equal("Giao một phần",row.DeliveryOutcome);
        Assert.Equal("Chưa xác định người thực hiện",new TripListRow(Row).Driver);
        Assert.Equal("Chưa có phân công hiện tại",new TripListRow(Row with{Status="WaitingAssignment",HasAssignmentHistory=true}).Driver);
    }
    [Fact]public void DeliveryResultFilterIsIndependentFromOperationalStatus()=>TripPlanningWorkflowTests.Sta(async()=>{
        using var model=new TripListViewModel(new TripWorkflowFixtureApi(),true);model.Trips.Add(new(Row with{DeliveryOutcome="Partial"}));model.Trips.Add(new(Row with{Id=2,Status="AwaitingReconciliation",DeliveryOutcome="Partial"}));model.Trips.Add(new(Row with{Id=3,DeliveryOutcome="Full"}));
        model.Outcome="Partial";Assert.Equal(2,model.View.Cast<TripListRow>().Count());model.Status="Completed";Assert.Single(model.View.Cast<TripListRow>());Assert.Equal("Giao một phần",model.View.Cast<TripListRow>().Single().DeliveryOutcome);await Task.CompletedTask;
    });
}
