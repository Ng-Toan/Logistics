using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class AiAssistantTests
{
    [Theory]
    [InlineData("ProviderUnavailable")]
    [InlineData("IncompleteModelOutput")]
    public async Task RetryButtonCarriesTheFailedTurnAcrossNetworkFailureInsteadOfBecomingAFreshMessage(string code)
    {
        var api = new Api(); await api.StartAsync(new(), default);
        var failed = new AiTurnResponse(Guid.NewGuid(), Guid.NewGuid(), 1, "Tôi đã chọn khách cho đề xuất.", null,
            "Failed", code, DateTimeOffset.UtcNow, Details: new(Guid.NewGuid(), "Action:SelectCustomer", Guid.NewGuid(), null,
                1, 2, 1, 0, code, null, null, null, []));
        api.Current = api.Current with { Turns = [failed] };
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        api.FailChat = true;
        Assert.Single(vm.Messages.OfType<AiErrorItem>()).Action!.Execute(null);
        await WaitUntil(() => api.ChatInputs.Count == 1 && !vm.IsBusy);
        var first = api.ChatInputs[0]; Assert.Equal(failed.Id, first.RetryOfTurnId); Assert.NotEqual(failed.ClientMessageId, first.ClientMessageId);
        api.FailChat = false;
        vm.Messages.OfType<AiErrorItem>().Single(e => e.Code == "Network").Action!.Execute(null);
        await WaitUntil(() => api.ChatInputs.Count == 2 && !vm.IsBusy);
        Assert.Equal(first.ClientMessageId, api.ChatInputs[1].ClientMessageId);
        Assert.Equal(failed.Id, api.ChatInputs[1].RetryOfTurnId);

        static async Task WaitUntil(Func<bool> complete)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!complete()) await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task OpeningEmptyHistoryDoesNotCreateAndFirstSendStartsOneGeneralConversation()
    {
        var api = new Api();
        using var vm = new AiAssistantViewModel(api);
        await vm.InitializeAsync();
        Assert.Equal(0, api.Starts);
        Assert.Null(vm.ConversationId);
        Assert.Empty(vm.Conversations);
        vm.Input = "Chào bạn";
        await vm.SendAsync();
        Assert.Equal(1, api.Starts);
        Assert.Single(api.ChatInputs);
        Assert.Null(api.Current.RequestId);
        Assert.Single(vm.Conversations);
    }

    [Fact]
    public async Task CloseReopenRestoresConversationAndNetworkErrorKeepsInputAndMessageIdentity()
    {
        var api = new Api(); using var vm = new AiAssistantViewModel(api);
        await vm.InitializeAsync(); vm.Input = "Gửi 500 kg";
        api.FailChat = true; await vm.SendAsync();
        Assert.Equal("Gửi 500 kg", vm.Input); var first = Assert.Single(api.ChatInputs).ClientMessageId;
        api.FailChat = false; await vm.SendAsync();
        Assert.Equal(first, api.ChatInputs.Last().ClientMessageId); Assert.Equal("", vm.Input);
        Assert.Contains(vm.Messages, m => m is AiMessageItem { Role: "Assistant" });
        using var reopened = new AiAssistantViewModel(api); await reopened.InitializeAsync();
        Assert.Equal(vm.Messages, reopened.Messages);
    }
    [Fact]
    public async Task LogoutOrContextSwitchIgnoresLateResponseAndClearsSensitiveDisplay()
    {
        var api = new Api(); using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        api.ChatGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Input = "Hồ sơ cũ"; var running = vm.SendAsync();
        vm.Reset();
        api.ChatGate.SetResult(api.Current with { Title = "Phản hồi muộn" });
        await running;
        Assert.Empty(vm.Messages); Assert.Empty(vm.Conversations); Assert.Null(vm.Proposal); Assert.False(vm.CanSend);
        Assert.Empty(vm.PlanCards);
    }
    [Fact]
    public async Task AmbiguousWriteBlocksFurtherConfirmationUntilReloadAndReusesStableCommandKey()
    {
        var api = new Api { WithProposal = true }; using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync(); await vm.NewAsync();
        Assert.True(vm.CanConfirm); api.FailConfirm = true;
        await vm.ConfirmAsync(); Assert.False(vm.CanConfirm);
        await vm.ConfirmAsync(); Assert.Single(api.Commands);
        await vm.ReloadAsync(); Assert.True(vm.CanConfirm);
        api.FailConfirm = false; await vm.ConfirmAsync();
        Assert.Equal(api.Commands[0].CommandKey, api.Commands[1].CommandKey);
        Assert.True(vm.CanOpenRequest); Assert.False(vm.CanConfirm);
    }
    [Fact]
    public async Task ExistingContextAndDisabledCapabilityNeverEnableChatOrDraftCreation()
    {
        var api = new Api { Enabled = false }; using var vm = new AiAssistantViewModel(api);
        await api.StartAsync(new(42, 3), CancellationToken.None);
        await vm.InitializeAsync();
        Assert.False(vm.CanSend); Assert.False(vm.CanConfirm); Assert.Contains("42", vm.Heading);
    }
    [Theory]
    [InlineData(360, 640)]
    [InlineData(480, 900)]
    public void PanelLoadsAndResizesWithSeparateChatAndInputRegions(double width, double height)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var vm = new AiAssistantViewModel(new Api { WithProposal = true,
                    Scenarios = [Scenario(false) with { SourceType = "Proposal" }, Scenario(true) with { SourceType = "Proposal" }] });
                vm.InitializeAsync().GetAwaiter().GetResult();
                vm.NewAsync().GetAwaiter().GetResult();
                var panel = new AiAssistantPanel(vm); panel.Measure(new Size(width, height)); panel.Arrange(new Rect(0, 0, width, height)); panel.UpdateLayout();
                Assert.Equal(width, panel.ActualWidth); Assert.Equal(height, panel.ActualHeight);
                Assert.True(panel.DesiredSize.Height <= height);
                var input = Descendants(panel).OfType<TextBox>().Single();
                Assert.True(input.ActualHeight >= 44); Assert.True(input.TranslatePoint(new Point(), panel).Y > height / 2);
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
    private sealed class Api : IAiAssistantApiClient
    {
        public bool Enabled = true, FailChat, FailConfirm, WithProposal;
        public IReadOnlyList<AiTimePlan>? Scenarios;
        public TaskCompletionSource<AiConversationResponse>? ChatGate;
        public List<AiChatInput> ChatInputs { get; } = [];
        public List<AiConfirmDraft> Commands { get; } = [];
        public AiConversationResponse Current { get; set; } = new(Guid.NewGuid(), null, null, "Tạo yêu cầu mới", 1, false, [], null);
        public Task<AiCapability> CapabilityAsync(CancellationToken ct) => Task.FromResult(new AiCapability(Enabled, "Fixture"));
        public int Starts { get; private set; }
        public Task<AiConversationHistoryPage> HistoryAsync(int offset, CancellationToken ct) => Task.FromResult(new AiConversationHistoryPage(
            Starts != 0 ? [new(Current.Id, Current.RequestId, Current.Title, Current.Version, DateTimeOffset.UtcNow)] : [], null));
        public Task<AiConversationResponse> StartAsync(StartAiConversation input, CancellationToken ct)
        {
            Starts++;
            Current = Current with { RequestId = input.RequestId, RequestVersion = input.RequestVersion,
                Title = input.RequestId is null ? "Tạo yêu cầu mới" : "Yêu cầu " + input.RequestId,
                Proposal = WithProposal ? new(Guid.NewGuid(), 1, new string('A', 64), new(),
                    new(true, false, [], [], new(1, "CUS001", "Fixture", "Individual", true)), Scenarios?.LastOrDefault()?.Plan, "Prepared", null, null, null, Scenarios) : null,
                Plan = WithProposal ? null : Scenarios?.LastOrDefault()?.Plan, PlanScenarios = WithProposal ? null : Scenarios };
            Current = Current with { Cards = Current.Proposal is { } p ?
                new[] { DraftCard(p) }.Concat((Scenarios ?? []).Select((s, i) => new AiCardResponse(s.Id, 0, i + 2, "TransportPlan", "Completed", null, null, null, new(Plan: s), null, DateTimeOffset.UtcNow))).ToArray()
                : (Scenarios ?? []).Select((s, i) => new AiCardResponse(s.Id, 0, i + 1, "TransportPlan", "Completed", null, null, null, new(Plan: s), null, DateTimeOffset.UtcNow)).ToArray() };
            return Task.FromResult(Current);
        }
        public Task<AiConversationResponse> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Current);
        public Task<AiConversationResponse> ChatAsync(Guid id, AiChatInput input, CancellationToken ct)
        {
            ChatInputs.Add(input);
            if (FailChat) throw new HttpRequestException("Injected network failure");
            if (ChatGate is not null) return ChatGate.Task;
            Current = Current with { Version = Current.Version + 1, Turns = [new(Guid.NewGuid(), input.ClientMessageId, 1,
                input.Text, "Cần khách và điểm lấy/giao.", "Completed", null, DateTimeOffset.UtcNow)] };
            return Task.FromResult(Current);
        }
        public Task<AiConversationResponse> EditAsync(Guid id, AiEditProposal input, CancellationToken ct)
        {
            Current = Current with { Proposal = Current.Proposal! with { Version = input.Version + 1, Payload = input.Payload, Plan = null, PlanScenarios = [] } };
            Current = Current with { Cards = (Current.Cards ?? []).Select(c => c with { Status = "Invalidated" }).Append(DraftCard(Current.Proposal!)).ToArray() };
            return Task.FromResult(Current);
        }
        public void InvalidatePlans() => Current = Current with { Plan = null, PlanScenarios = [], Cards = (Current.Cards ?? []).Select(c => c with { Status = "Invalidated" }).ToArray(), Proposal = Current.Proposal is { } p ? p with { Plan = null, PlanScenarios = [] } : null };
        public Task<AiDraftResult> ConfirmAsync(Guid id, AiConfirmDraft input, CancellationToken ct)
        {
            Commands.Add(input);
            if (FailConfirm) throw new HttpRequestException("Injected lost response");
            Current = Current with { Proposal = Current.Proposal! with { Status = "Created", RequestId = 9, RequestCode = "REQ000009" } };
            Current = Current with { Cards = Current.Cards!.Select(c => c.Kind == "DraftConfirmation" ? c with { Status = "Completed", Result = new(9, "REQ000009", "DRAFT") } : c).ToArray() };
            return Task.FromResult(new AiDraftResult(9, "REQ000009", "DRAFT"));
        }
        public Task<AiConversationResponse> ActOnCardAsync(Guid id, Guid cardId, AiCardAction input, CancellationToken ct)
        {
            Current = Current with { Cards = Current.Cards!.Select(c => c.Id == cardId ? c with { Status = input.Action == "Defer" ? "Deferred" : "Pending" } : c).ToArray() };
            return Task.FromResult(Current);
        }
        private static AiCardResponse DraftCard(AiProposalResponse p) => new(Guid.NewGuid(), 0, 1, "DraftConfirmation", "Pending", p.Id, p.Version, p.Fingerprint, new(Proposal: p), null, DateTimeOffset.UtcNow);
    }
}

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

public sealed class GeminiWpfCallReviewTests
{
    [Fact]
    public async Task BusyGuardAndPollingDoNotIssueSecondChatAndCardPostsOnlyAction()
    {
        var api = new CountingApi { WaitForReply = true }; using var vm = new AiAssistantViewModel(api);
        await vm.InitializeAsync(); vm.Input = "Tin nhắn mẫu";
        var send = vm.SendAsync(); await vm.SendAsync();
        Assert.Equal(1, api.Messages); Assert.False(vm.CanSend);
        await api.Polled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, api.Messages); Assert.True(api.Reads >= 1);
        api.Reply.SetResult(); await send;
        var reads = api.Reads; await vm.ReloadAsync(); Assert.Equal(reads + 1, api.Reads);
        await vm.SelectCustomerAsync(Guid.NewGuid(), 42);
        Assert.Equal(1, api.Messages); Assert.Equal(1, api.Actions);
    }
    [Fact]
    public async Task RetryAfterLostCompletedResponseOnlyReadsAndDoesNotPostAgain()
    {
        var api = new CountingApi { LoseCompletedResponse = true }; using var vm = new AiAssistantViewModel(api);
        await vm.InitializeAsync(); vm.Input = "Tin nhắn mẫu"; await vm.SendAsync();
        Assert.Equal(1, api.Messages);
        var error = Assert.Single(vm.Messages.OfType<AiErrorItem>()); Assert.Equal("Network", error.Code);
        error.Action!.Execute(null);
        await api.ReadAfterLoss.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var until = DateTime.UtcNow.AddSeconds(5);
        while (vm.IsBusy && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.False(vm.IsBusy); Assert.Equal(1, api.Messages); Assert.Single(api.Current.Turns);
    }
    [Theory]
    [InlineData("ToolLimit")]
    [InlineData("ModelCallLimit")]
    [InlineData("ContextLimit")]
    [InlineData("ProviderOutputLimit")]
    public void DistinctBackendLimitsKeepTheirIdentityAndSpecificMessage(string backendCode)
    {
        var presentation = AiErrorPresentation.ForCode(backendCode);
        Assert.Equal(backendCode, presentation.Code); Assert.False(presentation.Retry);
        Assert.DoesNotContain("chia yêu cầu", presentation.Message);
    }
    [Fact]
    public void DraftValidationDisplaysHumanMessagesWithoutTechnicalFieldPaths()
    {
        using var vm = new AiAssistantViewModel(new CountingApi());
        var p = new AiProposalResponse(Guid.NewGuid(), 1, new string('A', 64), new(),
            new(false, false, [new("CargoLots[0].WeightKg", "Missing", "Vui lòng bổ sung tổng kg của lô hàng.")], [], null), null, "Prepared", null, null, null);
        var card = new AiCardViewModel(new(Guid.NewGuid(), 0, 1, "DraftConfirmation", "Pending", p.Id, p.Version, p.Fingerprint,
            new(Proposal: p), null, DateTimeOffset.UtcNow), vm);
        Assert.Contains("Vui lòng bổ sung tổng kg", card.ProposalDetails); Assert.DoesNotContain("CargoLots", card.ProposalDetails);
        Assert.DoesNotContain("WeightKg", card.ProposalDetails);
    }
    [Fact]
    public async Task IneligibleCustomerCanBeViewedButCannotBeChosenForDraft()
    {
        var api = new CountingApi(); using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        var customer = new AiCustomerOption(42, "FIXTURE", "Khách mẫu", "Individual", false);
        AiCardResponse Card(string purpose) => new(Guid.NewGuid(), 0, 1, "CustomerChoice", "Pending", null, null, null,
            new(Customers: [customer], Purpose: purpose), null, DateTimeOffset.UtcNow);
        Assert.True(Assert.Single(new AiCardViewModel(Card("Lookup"), vm).Customers).Select.CanExecute(null));
        Assert.False(Assert.Single(new AiCardViewModel(Card("Draft"), vm).Customers).Select.CanExecute(null));
    }
    [Fact]
    public async Task WaitingTurnAllowsInputRestoresWithoutModelAndShowsSafeDetails()
    {
        var api = new CountingApi(); var turn = Guid.NewGuid();
        var details = new AiTurnDetails(turn, "Message", null, null, 1, 1, 0, 1, "AwaitingCustomer", null, null, null, []);
        api.Current = api.Current with { Turns = [new(turn, Guid.NewGuid(), 1, "Soạn yêu cầu", "Bạn chọn khách trên thẻ.", "Waiting", null,
            DateTimeOffset.UtcNow, Details: details)] };
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        vm.Input = "Dữ kiện bổ sung"; Assert.True(vm.CanSend); Assert.DoesNotContain(vm.Messages, m => m is AiErrorItem or AiProgressItem);
        var info = Assert.Single(vm.Messages.OfType<AiTurnInfoItem>()); Assert.Contains(turn.ToString(), info.Text); Assert.Contains("Chờ chọn khách", info.Text);
        await vm.ReloadAsync(); Assert.Equal("Dữ kiện bổ sung", vm.Input); Assert.Equal(0, api.Messages);
        using var restored = new AiAssistantViewModel(api); await restored.InitializeAsync();
        Assert.Contains(restored.Messages, m => m is AiTurnInfoItem); Assert.Equal(0, api.Messages);
    }
    private sealed class CountingApi : IAiAssistantApiClient
    {
        public int Messages, Reads, Actions;
        public bool WaitForReply, LoseCompletedResponse;
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Polled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadAfterLoss { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AiConversationResponse Current = new(Guid.NewGuid(), null, null, "Fixture", 1, false, [], null);
        public Task<AiCapability> CapabilityAsync(CancellationToken ct) => Task.FromResult(new AiCapability(true, "Fixture"));
        public Task<AiConversationHistoryPage> HistoryAsync(int offset, CancellationToken ct) => Task.FromResult(new AiConversationHistoryPage(
            [new(Current.Id, null, Current.Title, Current.Version, DateTimeOffset.UtcNow)], null));
        public Task<AiConversationResponse> StartAsync(StartAiConversation input, CancellationToken ct) => Task.FromResult(Current);
        public Task<AiConversationResponse> GetAsync(Guid id, CancellationToken ct)
        { Reads++; Polled.TrySetResult(); if (LoseCompletedResponse) ReadAfterLoss.TrySetResult(); return Task.FromResult(Current); }
        public async Task<AiConversationResponse> ChatAsync(Guid id, AiChatInput input, CancellationToken ct)
        {
            Messages++; if (WaitForReply) await Reply.Task.WaitAsync(ct);
            Current = Current with { Version = Current.Version + 2, Turns = [new(Guid.NewGuid(), input.ClientMessageId, 1,
                input.Text, "Câu trả lời mẫu", "Completed", null, DateTimeOffset.UtcNow)] };
            if (LoseCompletedResponse) throw new HttpRequestException("Synthetic lost response after server completion");
            return Current;
        }
        public Task<AiConversationResponse> ActOnCardAsync(Guid id, Guid card, AiCardAction input, CancellationToken ct)
        { Actions++; return Task.FromResult(Current); }
        public Task<AiConversationResponse> EditAsync(Guid id, AiEditProposal input, CancellationToken ct) => throw new NotSupportedException();
        public Task<AiDraftResult> ConfirmAsync(Guid id, AiConfirmDraft input, CancellationToken ct) => throw new NotSupportedException();
    }
}
