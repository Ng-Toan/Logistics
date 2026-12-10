using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class AiAssistantTests
{
    [Fact]
    public void LegacyCapacityConclusionIsNotPresentedAsCurrent()
    {
        var scenario = Scenario(false);
        var card = new AiTimePlanCard(scenario with
        {
            CapacityPolicyVersion = 1,
            Assessment = new([], 500, 999, null, null, "NoEligibleDrivers", DateTimeOffset.UtcNow,
                [new("D", "Driver", "Truck", "Ineligible", ["Thiếu thể tích m³"])], 0, 0)
        }, 1);
        Assert.Contains("hết hiệu lực", card.Text);
        Assert.Empty(card.DriverText); Assert.Empty(card.Overview);
        Assert.DoesNotContain("m³", card.Text);
    }
    [Fact]
    public async Task TimeCardsKeepOriginalAndTrialLabelsTimesAndBackendComparisonsSeparate()
    {
        var original = Scenario(false); var trial = Scenario(true);
        var api = new Api { Scenarios = [original, trial] };
        using var vm = new AiAssistantViewModel(api); await api.StartAsync(new(42, 7), CancellationToken.None); await vm.InitializeAsync();
        Assert.Equal(2, vm.PlanCards.Count);
        Assert.Contains("Theo yêu cầu", vm.PlanCards[0].Title); Assert.Contains("Phương án thử", vm.PlanCards[1].Title);
        Assert.Contains(original.Id.ToString("N"), vm.PlanCards[0].Technical);
        Assert.Contains(trial.Id.ToString("N"), vm.PlanCards[1].Technical);
        Assert.Contains("Giờ khách yêu cầu gốc: 25/12/2026 09:00:00 UTC+7", vm.PlanCards[1].Text);
        Assert.Contains("Giờ giao thử: 25/12/2026 10:00:00 UTC+7", vm.PlanCards[1].Text);
        Assert.Contains("So với giờ khách: Trễ hơn 10 phút", vm.PlanCards[1].Text);
        Assert.Contains("So với giờ giao thử: Sớm hơn 50 phút", vm.PlanCards[1].Text);
        Assert.Contains("Dự kiến trễ giờ khách", vm.PlanCards[1].Text);
        Assert.DoesNotContain(trial.Plan.Basis, vm.PlanCards[1].Text);
        Assert.Contains(trial.Plan.Basis, vm.PlanCards[1].Technical); Assert.False(vm.CanConfirm);
        api.InvalidatePlans(); await vm.ReloadAsync();
        Assert.Empty(vm.PlanCards); Assert.Contains("vô hiệu", vm.PlanText);
    }
    [Fact]
    public async Task EditingProposalClearsEveryTrialCardAndOldProposalVersion()
    {
        var api = new Api { WithProposal = true, Scenarios = [Scenario(true) with { SourceType = "Proposal" }] };
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync(); await vm.NewAsync();
        Assert.Single(vm.PlanCards); var old = vm.Proposal!;
        await vm.SaveProposalAsync(old.Payload, old.Id, old.Version);
        Assert.Empty(vm.PlanCards); Assert.Null(vm.Proposal!.Plan); Assert.Equal(old.Version + 1, vm.Proposal.Version);
    }
    [Fact]
    public void ReferencedTrialDisplaysEffectiveOrderAndTimeWithoutPriorDriverAssessment()
    {
        var trial = Scenario(true);
        var reference = Guid.NewGuid();
        var start = trial.Plan.StartAt!.Value.AddHours(1);
        var points = new[]
        {
            new AiPlanPoint(1, Guid.NewGuid(), "Pickup", "Kho A", true, true, null, null),
            new AiPlanPoint(2, Guid.NewGuid(), "Delivery", "Đích B", false, null, null, null),
            new AiPlanPoint(3, Guid.NewGuid(), "Delivery", "Đích C", true, false, null, null)
        };
        var order = new long[] { 1, 3, 2 };
        var card = new AiTimePlanCard(trial with
        {
            Overrides = trial.Overrides with { ScenarioId = reference, StartAt = start },
            Plan = trial.Plan with
            {
                StartAt = start,
                Stops = order.Select(id => new PlannedStop(id, points[(int)id - 1].Kind, 300, 1200, start, start, start.AddMinutes(20))).ToArray()
            },
            Assessment = new(points, 600, null, null, null, "NotChecked", null, [], 0, 0)
        }, 2);
        Assert.Contains("25/12/2026 09:00:00 UTC+7", card.Overview);
        Assert.Contains("Giờ khách yêu cầu gốc", card.Comparisons);
        Assert.Contains("3 điểm · 1 trong vùng · 1 ngoài vùng · 1 chưa đủ căn cứ", card.Schedule);
        Assert.True(card.Schedule.IndexOf("Đích C", StringComparison.Ordinal) < card.Schedule.IndexOf("Đích B", StringComparison.Ordinal));
        Assert.Contains("Đích B · Chưa xác nhận vị trí", card.Schedule);
        Assert.Contains(reference.ToString("N"), card.Technical);
        Assert.Empty(card.DriverText);
    }

    [Fact]
    public void AreaCardShowsAllThirtyPointsAndTheirStableIds()
    {
        var points = Enumerable.Range(1, 30).Select(id => new AiPlanPoint(id, Guid.NewGuid(), id == 1 ? "Pickup" : "Delivery",
            $"Điểm fixture {id}", id != 30, id == 30 ? null : id != 13, null, null)).ToArray();
        var trial = Scenario(false);
        var card = new AiTimePlanCard(trial with
        {
            Overrides = new(AreaOnly: true),
            Assessment = new(points, null, null, null, null, "NotChecked", null, [], 0, 0)
        }, 1);
        Assert.Contains("30 điểm · 28 trong vùng · 1 ngoài vùng · 1 chưa đủ căn cứ", card.Schedule);
        Assert.Contains("Điểm fixture 13 · Ngoài vùng", card.Schedule);
        Assert.Contains("Điểm fixture 30 · Chưa xác nhận vị trí", card.Schedule);
        Assert.Contains("#13 · Điểm fixture 13", card.Technical);
        Assert.Equal(31, card.Schedule.Split('\n').Length);
    }

    private static AiTimePlan Scenario(bool trial)
    {
        var start = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.FromHours(7));
        var baseline = new PlanningResult("Calculated", "source", [], [], [], "Fixture", 60, 3600, 1800,
            start, start.AddMinutes(61), start.AddMinutes(91), start.AddHours(1), 60, PlanningPolicy.CurrentVersion);
        var plan = trial ? baseline with { Basis = "trial-basis", DesiredDeliveryAt = start.AddHours(2), DeliveryDifferenceSeconds = -3000 } : baseline;
        return new(Guid.NewGuid(), trial ? "Trial" : "Original", "Request", 7, "source-fingerprint", start, start.AddHours(1),
            trial ? new(DesiredDeliveryAt: start.AddHours(2)) : new(), baseline, plan, trial ? 540 : 0, trial ? 600 : 60, start, ["Chưa kiểm xe/tài xế/ca."]) { CapacityPolicyVersion = PlanningPolicy.CapacityVersion };
    }
}
