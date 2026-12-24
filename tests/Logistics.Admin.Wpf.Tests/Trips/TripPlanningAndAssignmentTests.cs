using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;
using System.Net;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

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

public sealed class TripPlanningLayoutTests
{
    [Fact]
    public void TripFiltersOpenAcrossTheirSurfaceAndOfferCancelledStatus() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var view = new TripView(new TripWorkflowFixtureApi(), true);
        var window = new Window { Content = view, Width = 1100, Height = 700, ShowInTaskbar = false };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var status = (ComboBox)view.FindName("StatusFilter");
            await WorkspaceChoiceFilterAssertions.OpensFromFullSurface(status);
            await WorkspaceChoiceFilterAssertions.OpensFromFullSurface((ComboBox)view.FindName("OutcomeFilter"));
            status.SelectedValue = "Cancelled";
            Assert.Equal("Cancelled", view.Model.Status);
        }
        finally { window.Close(); }
    });

    [Theory][InlineData(1000,700)][InlineData(820,560)][InlineData(1280,800)]
    public void AssignmentFooterAndContentRemainReachableAcrossSizes(int width,int height)
        =>TripPlanningWorkflowTests.Sta(async()=>
        {
            using var model=new TripAssignmentViewModel(new TripWorkflowFixtureApi(),true);await model.SelectTripAsync(1);model.SelectedCandidate=model.Candidates[0];
            var panel=new TripAssignmentPanel{DataContext=model};Layout(panel,width,height);
            var button=(Button)panel.FindName("ConfirmAssignmentButton");
            var rect=button.TransformToAncestor(panel).TransformBounds(new Rect(button.RenderSize));
            Assert.True(rect.Left>=0 && rect.Top>=0 && rect.Right<=width+1 && rect.Bottom<=height+1,$"Footer outside viewport: {rect}");
            Assert.True(button.IsEnabled);
            var candidates = (DataGrid)panel.FindName("CandidateGrid");
            Assert.True(candidates.ActualHeight >= 240);
            Assert.True(Logistics.Admin.Wpf.Controls.NestedScrollBehavior.GetForwardWheel(candidates));
            var scroll=(ScrollViewer)panel.FindName("WorkspaceScroll");Assert.True(scroll.ViewportHeight>100);Assert.True(scroll.ExtentHeight>scroll.ViewportHeight);
        });

    [Fact]
    public void LongLegacyCodeAndSevenDigitCodeKeepSingleLineCells()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var view=new TripView(new TripWorkflowFixtureApi(),true);await view.Model.ReloadAsync();Layout(view,1280,760);
        var grid=(DataGrid)view.FindName("TripGrid");
        foreach(var row in view.Model.Trips.Take(3))
        {
            grid.ScrollIntoView(row);grid.UpdateLayout();
            var text=Assert.IsType<TextBlock>(grid.Columns[0].GetCellContent(row));
            Assert.Equal(TextWrapping.NoWrap,text.TextWrapping);Assert.Equal(row.TripCode,text.ToolTip);Assert.True(text.ActualHeight<28);
        }
    });
    private static void Layout(FrameworkElement element,double width,double height)
    {element.Measure(new(width,height));element.Arrange(new Rect(0,0,width,height));element.UpdateLayout();}
}

public sealed class DriverExplanationTests
{
    [Fact]
    public async Task LegacyVolumeCapacityRequiresRefreshRatherThanUnlockingAssignment()
    {
        var source = (await new TripWorkflowFixtureApi().CandidatesAsync(1))[0];
        var row = new DriverCandidateRow(source with { Conditions = source.Conditions!.Append(
            new DriverCondition("VolumeCapacity", "Passed", "Thể tích lịch sử", "", [], [])).ToArray() });
        Assert.False(row.Valid); Assert.False(row.Eligible);
        Assert.DoesNotContain("Thể tích", row.Passed);
    }
    [Fact]
    public void ActualRelatedButtonUsesSelectedResourceAndNeverBypassesStaffScope()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();using var vm=new TripAssignmentViewModel(api,true);await vm.SelectTripAsync(1);vm.SelectedCandidate=vm.Candidates[1];
        var panel=new TripAssignmentPanel{DataContext=vm};panel.Measure(new(1000,800));panel.Arrange(new Rect(0,0,1000,800));panel.UpdateLayout();
        static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++){var child=VisualTreeHelper.GetChild(parent,i);yield return child;foreach(var nested in Descendants(child))yield return nested;}}
        var button=Assert.Single(Descendants(panel).OfType<Button>(),b=>b.Tag is EvaluationResource {Kind:"Trip"});long requested=0;
        panel.RelatedTripRequested+=id=>requested=id;button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(9,requested);
        requested=0;vm.SelectedCandidate=vm.Candidates[0];button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(0,requested);
        using var staff=new TripAssignmentViewModel(api,false);panel.DataContext=staff;staff.SelectedCandidate=vm.Candidates[1];
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(0,requested);
    });
    [Fact]
    public void MixedReasonsKeepBothGroupsNumbersAndRelatedLinkWithoutStaleSelection()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new TripWorkflowFixtureApi();using var vm=new TripAssignmentViewModel(api,true);await vm.SelectTripAsync(1);
        vm.SelectedCandidate=vm.Candidates[1];var row=vm.SelectedCandidate;
        Assert.True(row.Valid);Assert.Equal("Không đáp ứng",row.Outcome);Assert.Contains("1 không đạt · 1 cần bổ sung",row.Summary);
        Assert.Contains("3000 kg",row.Failed);Assert.Contains("2500 kg",row.Failed);Assert.Contains("vượt 500 kg",row.Failed);Assert.DoesNotContain("m³",row.Failed);Assert.DoesNotContain("vượt",row.Passed);
        Assert.Contains("TRP-HISTORY",row.Missing);Assert.Equal(9,Assert.Single(row.RelatedTrips).Id);Assert.False(vm.CanAssign);
        vm.SelectedCandidate=vm.Candidates[0];Assert.DoesNotContain("TRP-HISTORY",vm.SelectedCandidate.Missing);Assert.Empty(vm.SelectedCandidate.RelatedTrips);Assert.True(vm.CanAssign);
        vm.SelectedCandidate=new(vm.Candidates[0].Source with {Outcome="FutureOutcome"});Assert.False(vm.CanAssign);await vm.AssignAsync();Assert.Null(api.LastAssignment);
    });

    [Theory][InlineData("Unknown")][InlineData("Eligible")][InlineData("InsufficientData")]
    public async Task MissingOrUnknownConditionStructureIsInvalidRatherThanBusinessInsufficiency(string outcome)
    {
        var source=(await new TripWorkflowFixtureApi().CandidatesAsync(1))[0] with {Outcome=outcome,Conditions=null};
        var row=new DriverCandidateRow(source);Assert.False(row.Valid);Assert.False(row.Eligible);Assert.Equal("Phản hồi không hợp lệ",row.Outcome);
        Assert.DoesNotContain("Chưa đủ dữ liệu",row.Outcome);Assert.Contains("Hãy làm mới",row.InvalidExplanation);
    }

    [Fact]
    public async Task InconsistentAggregateAndMissingRequiredCheckCannotUnlockAssignment()
    {
        var source=(await new TripWorkflowFixtureApi().CandidatesAsync(1))[0];
        var failed=source.Conditions!.Select(c=>c.Code=="WeightCapacity" ? c with {Outcome="Failed"} : c).ToArray();
        Assert.False(new DriverCandidateRow(source with {Conditions=failed}).Eligible);
        Assert.False(new DriverCandidateRow(source with {Conditions=source.Conditions!.Where(c=>c.Code!="Shift").ToArray()}).Valid);
        Assert.False(new DriverCandidateRow(source with {Conditions=[source.Conditions![0] with {Outcome="FutureValue"}]}).Valid);
    }

    [Theory][InlineData("Passed","Passed","Eligible")][InlineData("Passed","InsufficientData","InsufficientData")][InlineData("Failed","InsufficientData","Ineligible")]
    public void SharedAggregationKeepsDefiniteFailurePrecedence(string first,string second,string expected)
    {
        DriverCondition Check(string code,string state)=>new(code,state,"Kiểm tra","",[],[]);
        Assert.Equal(expected,DriverEvaluation.Aggregate([Check("WeightCapacity",first),Check("Connections",second)]));
    }
}

public sealed class AssignedTripReplanTests
{
    [Fact]
    public void PanelRequiresPreviewAndPreservesConcurrencyBasisThroughSaveAndUnknownOutcome()
    {
        Exception? failure=null;
        var thread=new Thread(()=>{
            try {
                var api=new ReplanClient();
                var type=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.AssignedTripReplanPanel")!;
                var panel=(ScrollViewer)Activator.CreateInstance(type,BindingFlags.NonPublic|BindingFlags.Instance,null,[api,31L],null)!;
                T Field<T>(string name)=>(T)type.GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(panel)!;
                var day=Field<DatePicker>("day");var hour=Field<TextBox>("hour");
                var preview=Field<Button>("previewButton");var save=Field<Button>("saveButton");var message=Field<TextBlock>("feedback");
                Assert.False(save.IsEnabled);day.SelectedDate=new DateTime(2030,1,7);hour.Text="09";
                preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.True(save.IsEnabled);
                hour.Text="10";Assert.False(save.IsEnabled);
                preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1,api.Saves);Assert.Equal(7,api.Saved!.RowVersion);Assert.Equal(71,api.Saved.AssignmentId);
                Assert.Equal("manifest",api.Saved.Basis);Assert.Equal("fingerprint",api.Saved.PreviewBasis);Assert.NotEqual(Guid.Empty,api.Saved.CommandId);
                Assert.Equal(TimeSpan.FromHours(7),api.Saved.StartAt.Offset);Assert.Equal(10,api.Saved.StartAt.Hour);
                Assert.False(save.IsEnabled);Assert.Contains("Đã lưu",message.Text);
                api.Unknown=true;preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(2,api.Saves);Assert.False(save.IsEnabled);Assert.Contains("đối chiếu backend",message.Text);
                api.Eligible=false;preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.False(save.IsEnabled);
                Assert.Contains("còn bàn giao",message.Text);
            }catch(Exception e){failure=e;}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class ReplanClient:ITripApiClient
    {
        public bool Unknown,Eligible=true;public int Saves;public AssignedReplanInput? Saved;
        private PlanningResult Plan(DateTimeOffset start)=>new("Calculated","manifest",[],[],[],"fixture",600,2400,1800,start,start.AddMinutes(50),start.AddMinutes(80),null,null);
        public Task<AssignedReplanPreview> PreviewAssignedPlanAsync(long id,PlanningInput input,CancellationToken token=default)
            =>Task.FromResult(new AssignedReplanPreview(7,71,Plan(input.StartAt!.Value),new(8,"DRV-8","Fixture",1,"Xe",Eligible?"Eligible":"InsufficientData",
                Eligible?[]:[new("CompanyWorkUnresolved","Chuyến trước còn bàn giao")],1,[]),"fingerprint"));
        public Task<PlanningResult> ReplanAssignedAsync(long id,AssignedReplanInput input,CancellationToken token=default)
        {Saved=input;Saves++;return Unknown?Task.FromException<PlanningResult>(new AuthenticationApiException("Mất phản hồi"){OutcomeUnknown=true}):Task.FromResult(Plan(input.StartAt));}
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> GetAsync(long id,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input,CancellationToken token=default)=>throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id,UpdateTripTimeRequest input,CancellationToken token=default)=>throw new NotSupportedException();
    }
    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    public void ReplanInputKeepsVietnamWallTimeIndependentlyOfPickerKind(DateTimeKind kind)
    {
        var method=typeof(TripDetailWindow).Assembly.GetType("Logistics.Admin.Wpf.Views.Trips.AssignedTripReplanPanel")!
            .GetMethod("TryReadStart",BindingFlags.NonPublic|BindingFlags.Static)!;
        object?[] args=[new DateTime(2030,1,7,0,0,0,kind),"11","15",null];
        Assert.Equal(true,method.Invoke(null,args));
        var result=Assert.IsType<DateTimeOffset>(args[3]);
        Assert.Equal(new DateTime(2030,1,7,11,15,0),result.DateTime);
        Assert.Equal(TimeSpan.FromHours(7),result.Offset);
        Assert.Equal(new DateTime(2030,1,7,4,15,0,DateTimeKind.Utc),result.UtcDateTime);
        foreach(var (h,m) in new[]{("24","00"),("11","60"),("-1","10"),("","00")})
            Assert.Equal(false,method.Invoke(null,[args[0],h,m,null]));
    }
}
