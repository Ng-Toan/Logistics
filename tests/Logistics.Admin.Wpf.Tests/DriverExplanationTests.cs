using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Trips;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Views.Trips;

namespace Logistics.Admin.Wpf.Tests;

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
