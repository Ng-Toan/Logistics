using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;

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
                if (Environment.GetEnvironmentVariable("LOGISTICS_LOG36_UI_OUTPUT") is { Length: > 0 } output)
                {
                    System.IO.Directory.CreateDirectory(output);
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, (int)height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(panel);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var stream = System.IO.File.Create(System.IO.Path.Combine(output, $"ai-panel-{width}-{height}.png")); encoder.Save(stream);
                }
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
