using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class AiAssistantTests
{
    [Fact]
    public void FailedOptimizationIsNotPresentedAsSuccessfulOrKeepingTheCurrentOrder()
    {
        var scenario = Scenario(false) with { Assessment = new([], 500, null, null, "Chưa hoàn tất tối ưu.", "InsufficientData", null, [], 1, 1)
            { OptimizationOutcome = "Incomplete", DriverPolicyVersion = PlanningPolicy.DriverCandidateVersion } };
        var card = new AiTimePlanCard(scenario, 1);
        Assert.Contains("Chưa hoàn tất tối ưu", card.Conclusion); Assert.DoesNotContain("Giữ thứ tự", card.Comparisons);
    }

    [Fact]
    public void ReferenceComparisonNamesSelectedTimeBasisWithoutExposingItsIdInMainText()
    {
        var reference = Guid.NewGuid(); var scenario = Scenario(false) with { Assessment = new(
            Enumerable.Range(1, 3).Select(id => new AiPlanPoint(id, null, id == 1 ? "Pickup" : "Delivery", "Điểm " + id, true, true, null, null)).ToArray(), 500, null,
            new([1, 2, 3], [1, 3, 2], 1000, 900, 120, 100, true, "fixture", -100, -20), null, "NotChecked", null, [], 2, 1)
            { OptimizationOutcome = "Completed", ComparedScenarioId = reference } };
        var card = new AiTimePlanCard(scenario, 1);
        Assert.Contains("So sánh với phương án đã chọn", card.Comparisons);
        Assert.DoesNotContain(reference.ToString(), card.Text); Assert.Contains(reference.ToString(), card.Technical);
    }
}
