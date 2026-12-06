using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class AiAssistantTests
{
    [Fact]
    public async Task TimeCardsKeepOriginalAndTrialLabelsTimesAndBackendComparisonsSeparate()
    {
        var original = Scenario(false); var trial = Scenario(true);
        var api = new Api { Scenarios = [original, trial] };
        using var vm = new AiAssistantViewModel(api); await api.StartAsync(new(42, 7), CancellationToken.None); await vm.InitializeAsync();
        Assert.Equal(2, vm.PlanCards.Count);
        Assert.Contains("Theo hồ sơ", vm.PlanCards[0].Title); Assert.Contains("Phương án thử", vm.PlanCards[1].Title);
        Assert.Contains(original.Id.ToString("N")[..8], vm.PlanCards[0].Title);
        Assert.Contains(trial.Id.ToString("N")[..8], vm.PlanCards[1].Title);
        Assert.Contains("Giờ khách yêu cầu gốc: 25/12/2026 09:00:00 UTC+7", vm.PlanCards[1].Text);
        Assert.Contains("Giờ giao thử: 25/12/2026 10:00:00 UTC+7", vm.PlanCards[1].Text);
        Assert.Contains("Chênh với giờ khách gốc: 10 phút", vm.PlanCards[1].Text);
        Assert.Contains("Chênh với mốc giao phương án: -50 phút", vm.PlanCards[1].Text);
        Assert.Contains("Chưa sửa hồ sơ, chưa đặt lịch", vm.PlanCards[1].Text);
        Assert.Contains(trial.Plan.Basis, vm.PlanCards[1].Text); Assert.False(vm.CanConfirm);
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
    private static AiTimePlan Scenario(bool trial)
    {
        var start = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.FromHours(7));
        var baseline = new PlanningResult("Calculated", "source", [], [], [], "Fixture", 60, 3600, 1800,
            start, start.AddMinutes(61), start.AddMinutes(91), start.AddHours(1), 60);
        var plan = trial ? baseline with { Basis = "trial-basis", DesiredDeliveryAt = start.AddHours(2), DeliveryDifferenceSeconds = -3000 } : baseline;
        return new(Guid.NewGuid(), trial ? "Trial" : "Original", "Request", 7, "source-fingerprint", start, start.AddHours(1),
            trial ? new(DesiredDeliveryAt: start.AddHours(2)) : new(), baseline, plan, trial ? 540 : 0, trial ? 600 : 60, start, ["Chưa kiểm xe/tài xế/ca."]);
    }
}
