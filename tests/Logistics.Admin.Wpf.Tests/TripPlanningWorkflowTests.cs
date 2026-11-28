using System.Net;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed class TripPlanningWorkflowTests
{
    [Fact]
    public void DepotOvertimeWarningRemainsSeparateAndAppearsInAssignmentConfirmation()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();using var vm=new TripAssignmentViewModel(api,true);await vm.SelectTripAsync(1);
        var source=vm.Candidates[0].Source;
        var warning=new PlanningWarning("DepotReturnAfterShift","Chỉ xác nhận sau khi đã trao đổi với tài xế ngoài hệ thống.",
            TripWorkflowFixtureApi.Start.AddHours(2),TripWorkflowFixtureApi.Start.AddHours(1),3600);
        vm.SelectedCandidate=new DriverCandidateRow(source with { Warnings=[warning],Connections=[..source.Connections,
            new(1,"TerminalReturn",600,null,"PlannedOccupiedUntil",TripWorkflowFixtureApi.Start.AddMinutes(80),
                TripCode:"TRIP-000023",Outcome:"Passed",ArrivalAt:TripWorkflowFixtureApi.Start.AddMinutes(90),Mode:"ToDepot")] });
        Assert.True(vm.SelectedCandidate.Valid);Assert.True(vm.CanAssign);Assert.Contains(warning.Message,vm.Confirmation);
        Assert.Contains("60 phút",vm.SelectedCandidate.Warnings);
        Assert.False(new DriverCandidateRow(source with {ChainBasis=null}).Valid);
        Assert.False(new DriverCandidateRow(source with {Outcome="Unexpected"}).Valid);
    });
    [Fact]
    public void PreviewMustBeSavedThenReadAgainBeforeVersionedAssignment()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi {SavedPlan=false}; using var vm=new TripAssignmentViewModel(api,true);
        await vm.SelectTripAsync(1); vm.SelectedCandidate=vm.Candidates[0]; Assert.False(vm.CanAssign);
        await vm.PreviewAsync(); Assert.True(vm.HasPreview); Assert.False(vm.CanAssign); Assert.Null(vm.Saved!.Plan);
        await vm.SavePlanAsync(); Assert.Equal(7,api.LastPlan!.RowVersion); Assert.Equal("basis-1",api.LastPlan.Basis);
        Assert.Equal(8,vm.Saved!.RowVersion); Assert.Null(vm.Preview); Assert.Null(vm.SelectedCandidate);
        vm.SelectedCandidate=vm.Candidates[0]; Assert.True(vm.CanAssign); await vm.AssignAsync();
        Assert.Equal((1L,42L,8L,"basis-1"),api.LastAssignment);
        Assert.Equal("Assigned",vm.Detail!.Trip.Status); Assert.Single(vm.History); Assert.False(vm.CanAssign);
    });

    [Theory][InlineData(1)][InlineData(2)]
    public void RejectedAndUnknownCandidatesRemainInspectableButCannotAssign(int index)=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi(); using var vm=new TripAssignmentViewModel(api,true);
        await vm.SelectTripAsync(1); vm.SelectedCandidate=vm.Candidates[index];
        Assert.False(vm.CanAssign); Assert.NotEmpty(vm.SelectedCandidate.Reasons); await vm.AssignAsync();
        Assert.Null(api.LastAssignment); vm.OnlyEligible=true; Assert.Single(vm.CandidateView.Cast<object>());
        vm.OnlyEligible=false; Assert.Equal(3,vm.CandidateView.Cast<object>().Count());
    });

    [Fact]
    public void StalePlanCannotBeOverriddenByEligibleCandidate()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi {CurrentPlan=false}; using var vm=new TripAssignmentViewModel(api,true);
        await vm.SelectTripAsync(1); vm.SelectedCandidate=vm.Candidates[0]; Assert.False(vm.CanAssign);
    });

    [Fact]
    public void ConflictRequiresExplicitReloadAndFreshSelectionWithoutRetry()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi(); using var vm=new TripAssignmentViewModel(api,true); await vm.SelectTripAsync(1);
        vm.SelectedCandidate=vm.Candidates[0]; api.AssignOverride=()=>throw new AuthenticationApiException("Chuyến đã thay đổi.",HttpStatusCode.Conflict);
        int reads=api.Calls.Count(c=>c.StartsWith("get:")); await vm.AssignAsync();
        Assert.True(vm.NeedsReload); Assert.Null(vm.SelectedCandidate); Assert.Equal(reads,api.Calls.Count(c=>c.StartsWith("get:")));
        await vm.AssignAsync(); Assert.Single(api.Calls,c=>c.StartsWith("assign:"));
        await vm.ReloadAsync(); Assert.False(vm.NeedsReload); Assert.Null(vm.SelectedCandidate);
    });

    [Fact]
    public void TimeoutAfterCommitIsReconciledByHistoryAndNeverAutomaticallyResent()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi(); using var vm=new TripAssignmentViewModel(api,true); await vm.SelectTripAsync(1); vm.SelectedCandidate=vm.Candidates[0];
        api.AssignOverride=()=>{api.Assigned=true;api.Version++;throw new AuthenticationApiException("Chưa rõ kết quả.",isTimeout:true){OutcomeUnknown=true};};
        await vm.AssignAsync(); Assert.True(vm.OutcomeUnknown); Assert.True(vm.NeedsReload); Assert.False(vm.CanAssign);
        await vm.AssignAsync(); Assert.Single(api.Calls,c=>c.StartsWith("assign:"));
        await vm.ReloadAsync(); Assert.False(vm.OutcomeUnknown); Assert.Equal("Assigned",vm.Detail!.Trip.Status); Assert.Single(vm.History);
    });

    [Fact]
    public void DoubleClickDoesNotSubmitTwice()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi(); using var vm=new TripAssignmentViewModel(api,true); await vm.SelectTripAsync(1); vm.SelectedCandidate=vm.Candidates[0];
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); api.AssignOverride=()=>gate.Task;
        var first=vm.AssignAsync(); var second=vm.AssignAsync(); Assert.True(vm.IsBusy); Assert.Single(api.Calls,c=>c.StartsWith("assign:"));
        gate.SetResult(); await Task.WhenAll(first,second);
    });

    [Fact]
    public void LateTripAndPreviewResponsesCannotOverwriteNewSelectionOrClosedView()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi(); var late=new TaskCompletionSource<TripDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.GetOverride=id=>id==1 ? late.Task : Task.FromResult(api.Detail(id)); using var vm=new TripAssignmentViewModel(api,true);
        var old=vm.SelectTripAsync(1); await vm.SelectTripAsync(2); late.SetResult(api.Detail(1)); await old; Assert.Equal(2,vm.Detail!.Trip.Id);
        var preview=new TaskCompletionSource<PlanningResult>(TaskCreationOptions.RunContinuationsAsynchronously);api.PreviewOverride=_=>preview.Task;
        var oldPreview=vm.PreviewAsync(); await vm.SelectTripAsync(3); preview.SetResult(api.Plan(2)); await oldPreview;
        Assert.Equal(3,vm.Detail!.Trip.Id); Assert.Null(vm.Preview);
        var last=new TaskCompletionSource<TripDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);api.GetOverride=_=>last.Task;
        var loading=vm.SelectTripAsync(4); vm.Dispose();last.SetResult(api.Detail(4));await loading;Assert.Null(vm.Detail);Assert.False(vm.CanAssign);
    });

    [Fact]
    public void StaffNeverCallsAdminPlanningCandidatesHistoryOrWrites()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi(); using var vm=new TripAssignmentViewModel(api,false);
        await vm.SelectTripAsync(1);await vm.PreviewAsync();await vm.SavePlanAsync();await vm.AssignAsync();
        Assert.Equal(new[]{"get:1"},api.Calls); Assert.False(vm.ShowManagement);
    });

    [Fact]
    public void ServerTimesShiftAndActualConnectionAreDisplayedWithoutRecalculation()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi(); using var vm=new TripAssignmentViewModel(api,true);await vm.SelectTripAsync(1);
        vm.SelectedCandidate=vm.Candidates[0];
        Assert.Contains("13:50",vm.SavedPresentation!.Completion);Assert.Contains("14:20",vm.SavedPresentation.Occupied);
        Assert.Contains("14:00",vm.SelectedCandidate.Shift);Assert.Contains("Hoàn tất thực tế",vm.SelectedCandidate.Connections);
        Assert.Contains("120 phút",vm.SelectedCandidate.Connections);Assert.True(vm.CanAssign);
    });

    [Fact]
    public void LegacyAndOtherStatusesRemainSearchableWithoutInventingOccupiedEnd()=>Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();using var vm=new TripListViewModel(api,true);await vm.ReloadAsync();
        Assert.Equal(6,vm.Trips.Count);vm.Status="Paused";Assert.Single(vm.View.Cast<object>());
        vm.Status="AwaitingReconciliation";Assert.Single(vm.View.Cast<object>());vm.Status="Completed";Assert.Single(vm.View.Cast<object>());
        vm.Status="";vm.Search="TRP-";var legacy=Assert.Single(vm.View.Cast<TripListRow>());
        Assert.Equal("—",legacy.Occupied);Assert.Contains("Chưa có kế hoạch",legacy.Start);
        vm.Search="1000000";Assert.Equal("TRIP-1000000",Assert.Single(vm.View.Cast<TripListRow>()).TripCode);
    });

    internal static void Sta(Func<Task> action,int timeoutSeconds=30)
    {
        Exception? error=null;
        var thread=new Thread(()=>
        {
            var dispatcher=Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async()=>{try{await action();}catch(Exception ex){error=ex;}finally{dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);}});
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(timeoutSeconds)));
        if(error is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
