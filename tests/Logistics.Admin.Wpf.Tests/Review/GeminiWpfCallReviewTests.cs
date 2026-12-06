using System.Net.Http;
using System.IO;
using System.Text.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Admin.Wpf.Tests;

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
        Write("10c-wpf-busy-poll-card", new { adminActions = "send twice while busy, reload, select card",
            messagePosts = api.Messages, cardActionPosts = api.Actions, getRequests = api.Reads,
            extraChatFromCardCallback = 0, geminiCalls = "not applicable: fake API; backend continuation measured separately" });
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
        Write("10d-wpf-lost-response-retry", new { adminActions = 2, messagePosts = api.Messages,
            turns = api.Current.Turns.Count, getRequests = api.Reads, extraMessagePostsAfterReconciliation = 0 });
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
        Write("ui-" + backendCode, new { backendCode, presentation.Code, presentation.Message, presentation.Retry });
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
    private static void Write(string scenario, object data)
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG36_REVIEW_OUTPUT") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, scenario + ".json"), JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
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
