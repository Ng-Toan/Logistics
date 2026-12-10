using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class AiConversationPresentationTests
{
    [Fact]
    public Task RetryChainShowsOneUserBubbleAndOnlyTheLatestErrorWhileKeepingEveryDiagnostic() => Sta(async () =>
    {
        var root = Guid.NewGuid(); var retry = Guid.NewGuid(); var done = Guid.NewGuid();
        AiTurnDetails Details(Guid id, string source, Guid? parent) => new(id, source, null, parent, 1, 1, 0, 0, "ProviderUnavailable", null, null, null, []);
        var original = new AiTurnResponse(root, Guid.NewGuid(), 1, "Soạn yêu cầu vận chuyển", null, "Failed", "ProviderUnavailable", DateTimeOffset.UtcNow,
            Details: Details(root, "Message", null));
        var second = original with { Id = retry, ClientMessageId = Guid.NewGuid(), Sequence = 2, Details = Details(retry, "Retry", root) };
        var source = Sample(false) with { Turns = [original, second], Cards = [], Proposal = null };
        var api = new ChatApi(source); using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        Assert.Single(vm.Messages.OfType<AiMessageItem>(), m => m.Role == "User");
        Assert.Single(vm.Messages.OfType<AiErrorItem>()); Assert.Equal(2, vm.Messages.OfType<AiTurnInfoItem>().Count());
        api.Current = source with { Turns = [original, second, second with { Id = done, ClientMessageId = Guid.NewGuid(), Sequence = 3,
            Status = "Completed", ErrorCode = null, Answer = "Đã nhận", Details = Details(done, "Retry", retry) }] };
        await vm.ReloadAsync(); Assert.Empty(vm.Messages.OfType<AiErrorItem>());
        Assert.Single(vm.Messages.OfType<AiMessageItem>(), m => m.Role == "User"); Assert.Equal(3, vm.Messages.OfType<AiTurnInfoItem>().Count());
        // Identical text sent deliberately is a separate message, not guessed to be a retry.
        api.Current = api.Current with { Turns = api.Current.Turns.Append(original with { Id = Guid.NewGuid(), ClientMessageId = Guid.NewGuid(), Sequence = 4,
            Details = null }).ToArray() };
        await vm.ReloadAsync(); Assert.Equal(2, vm.Messages.OfType<AiMessageItem>().Count(m => m.Role == "User"));
    });

    [Theory]
    [InlineData("draft", 360)]
    [InlineData("plan", 360)]
    [InlineData("stale", 360)]
    [InlineData("missing", 420)]
    public Task StructuredCardsRenderLongPointsCargoAndDriversWithoutHorizontalOverflow(string state, int width) => Sta(async () =>
    {
        var source = Sample(false); var draft = source.Cards!.Single(k => k.Kind == "DraftConfirmation");
        var p = source.Proposal!; var trial = source.Cards!.Single(k => k.Kind == "TransportPlan").Data.Plan!;
        var points = p.Payload.Stops.Select((s, i) => new AiPlanPoint(i + 1, s.ClientKey, s.StopType == "PICKUP" ? "Pickup" : "Delivery",
            s.Address + ", đường địa chỉ rất dài, phường mẫu, Thành phố Hồ Chí Minh, Việt Nam", true, true, null, null)).ToArray();
        trial = trial with { CapacityPolicyVersion = PlanningPolicy.CapacityVersion, UncheckedConditions = ["Đánh giá tại thời điểm kiểm tra; chưa phân công hoặc giữ lịch."],
            Plan = trial.Plan with { Stops = points.Select(pt => new PlannedStop(pt.StopId, pt.Kind, 900, 300, trial.Plan.StartAt, trial.Plan.StartAt, trial.Plan.CompletionAt)).ToArray() },
            Assessment = new(points, 900, null, null, null, "Eligible", DateTimeOffset.UtcNow,
                Enumerable.Range(1, 12).Select(i => new AiPlanDriver("TX" + i, "Tài xế mẫu " + i, "Xe tải nhẹ", i <= 2 ? "Eligible" : "Ineligible",
                    i <= 2 ? [] : ["Quá tải trọng kg của xe; chưa đủ điều kiện thực hiện"], WeightCapacityKg: i <= 2 ? 2500 : 500)).ToArray(), 1, 0, 12)
                { ShiftCoveredCount = 12, OutsideShiftCount = 5, DriverPolicyVersion = PlanningPolicy.DriverCandidateVersion } };
        var card = state is "plan" or "stale" ? source.Cards!.Single(k => k.Kind == "TransportPlan") with
            { AfterTurnSequence = 0, Status = state == "stale" ? "Invalidated" : "Completed", Data = new(Plan: trial) } : draft with { AfterTurnSequence = 0 };
        if (state == "missing")
        {
            var payload = System.Text.Json.JsonSerializer.SerializeToNode(p.Payload)!;
            payload["CargoLots"]![1]!["WeightKg"] = null;
            p = p with { Payload = System.Text.Json.JsonSerializer.Deserialize<Logistics.Contracts.TransportRequests.CreateTransportRequestDraftRequest>(payload.ToJsonString())!,
                Validation = p.Validation with { CanCreateDraft = false, Issues = [new("CargoLots[1].WeightKg", "Missing", "Vui lòng nhập khối lượng.")] } };
            Assert.Contains("chưa đầy đủ", new AiDraftPreviewCard(p).Weight);
            card = card with { Data = new(Proposal: p) };
        }
        var api = new ChatApi(source with { Turns = [], Cards = [card], Proposal = p }); using var vm = new AiAssistantViewModel(api);
        await vm.InitializeAsync(); var panel = new AiAssistantPanel(vm); var window = Show(panel, width, 900);
        try
        {
            await Layout(); var scroll = (ScrollViewer)panel.FindName("TranscriptScroll"); scroll.ScrollToTop(); await Layout();
            Assert.True(scroll.ScrollableWidth < 1); Capture(panel, "structured-" + state + "-top");
            scroll.ScrollToBottom(); await Layout(); Capture(panel, "structured-" + state + "-bottom");
            if (state == "plan")
            {
                var details = Tree(panel).OfType<Expander>().Single(e => Equals(e.Header, "Chi tiết đánh giá"));
                Assert.False(details.IsExpanded); details.IsExpanded = true; await Layout(); scroll.ScrollToBottom(); await Layout();
                Capture(panel, "structured-plan-driver-details"); Assert.True(scroll.ScrollableWidth < 1);
                var projection = Assert.Single(vm.Messages.OfType<AiInteractionItem>()).Card.PlanCard!;
                Assert.Equal(2, projection.EligibleDrivers.Count); Assert.Equal(10, projection.DriverDetails.Count);
                Assert.DoesNotContain("Tài xế mẫu", projection.DriverText);
            }
            if (state == "stale") Assert.Empty(Assert.Single(vm.Messages.OfType<AiInteractionItem>()).Card.PlanCard!.EligibleDrivers);
        }
        finally { window.Close(); }
    });
}
