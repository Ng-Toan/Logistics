using System.Collections.ObjectModel;
using System.Net.Http;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class AiAssistantViewModel(IAiAssistantApiClient api) : BaseViewModel, IDisposable
{
    private CancellationTokenSource lifetime = new();
    private int generation;
    private bool disposed, busy, enabled, selectingHistory, unknownWrite;
    private int? historyOffset;
    private AiConversationResponse? conversation;
    private AiConversationSummary? selectedConversation;
    private (Guid Id, string Text, Guid? RetryOfTurnId)? pending;
    private AiErrorItem? localError;
    private string input = "", status = "", workingText = "Đang gửi tin nhắn…";
    private readonly Dictionary<Guid, string> drafts = [];
    private readonly Dictionary<Guid, (Guid Id, string Text, Guid? RetryOfTurnId)> pendingDrafts = [];
    private readonly Dictionary<string, Guid> cardCommands = [];
    private static readonly string[] NewSuggestions = ["Tra cứu khách hàng", "Kiểm tra yêu cầu theo mã", "Soạn yêu cầu vận chuyển mới"];
    private static readonly string[] RequestSuggestions = ["Kiểm tra thông tin còn thiếu", "Phân tích thời gian thực hiện", "Thử lấy muộn hơn một giờ, chưa sửa hồ sơ"];
    public ObservableCollection<AiConversationSummary> Conversations { get; } = [];
    public ObservableCollection<AiConversationItem> Messages { get; } = [];
    public ObservableCollection<AiConversationItem> Timeline => Messages;
    public Guid? ConversationId => conversation?.Id;
    public CancellationToken SessionCancellation => lifetime.Token;
    public bool HasUncertainWrite => unknownWrite;
    public string Input { get => input; set { SetProperty(ref input, value); Notify(); } }
    public string Status { get => status; private set => SetProperty(ref status, value); }
    public bool IsBusy { get => busy; private set { SetProperty(ref busy, value); Notify(); } }
    public bool CanSend => enabled && !IsBusy && conversation?.IsProcessing != true && !unknownWrite &&
        (conversation is not null || SelectedConversation is null) &&
        !string.IsNullOrWhiteSpace(Input) && Input.Length <= 8000;
    public string SendLabel => IsBusy ? "…" : "↑";
    public string InputHint => Input.Length > 8000 ? "Tối đa 8.000 ký tự" : $"{Input.Length:N0}/8.000 · Shift+Enter xuống dòng";
    public bool IsEmpty => (conversation?.Turns.Count ?? 0) == 0 && (conversation?.Cards?.Count ?? 0) == 0 && pending is null;
    public string WelcomeDescription => conversation?.RequestId is null ? "Bạn có thể tra cứu khách hàng, đọc yêu cầu theo mã hoặc chuẩn bị bản nháp vận chuyển."
        : "Mình có thể đọc hồ sơ này, kiểm tra thông tin thiếu và so sánh thời gian thực hiện. Những phương án thử không sửa hồ sơ hay đặt lịch.";
    public string Heading => conversation?.Title ?? "Cuộc trao đổi mới";
    public string HistoryHeading => $"Lịch sử trao đổi · {Conversations.Count}";
    public bool HasMoreHistory => historyOffset.HasValue;
    public IReadOnlyList<string> Suggestions => conversation?.RequestId is null ? NewSuggestions : RequestSuggestions;
    public AiProposalResponse? Proposal => conversation?.Proposal;
    public IReadOnlyList<AiTimePlanCard> PlanCards => (Proposal?.PlanScenarios ?? []).Concat(conversation?.PlanScenarios ?? []).OrderBy(p => p.CalculatedAt)
        .Select((p, index) => new AiTimePlanCard(p, index + 1)).ToArray();
    public string PlanText => PlanCards.Count == 0 ? "Chưa có phương án hoặc kết quả cũ đã vô hiệu." : "";
    public bool CanEdit => !IsBusy && !unknownWrite && Proposal?.Status == "Prepared";
    public bool CanConfirm => !IsBusy && !unknownWrite && conversation?.Cards?.Any(c =>
        c.Kind == "DraftConfirmation" && c.Status == "Pending" && c.Data.Proposal?.Validation.CanCreateDraft == true) == true;
    public bool CanOpenRequest => conversation?.Cards?.Any(c => c.Result is { RequestId: > 0 }) == true;
    public long? CreatedRequestId => conversation?.Cards?.FirstOrDefault(c => c.Result is { RequestId: > 0 })?.Result?.RequestId;
    public Func<AiCardResponse, Task>? EditProposalRequested { get; set; }
    public Func<AiCardResponse, Task>? PickLocationRequested { get; set; }
    public Action<long>? OpenRequestRequested { get; set; }
    public Action? FocusComposerRequested { get; set; }
    public Action<Guid>? ShowPlanRequested { get; set; }
    public AiConversationSummary? SelectedConversation
    {
        get => selectedConversation;
        set
        {
            if (!SetProperty(ref selectedConversation, value) || selectingHistory || value is null || value.Id == conversation?.Id) return;
            _ = OpenHistoryAsync(value);
        }
    }
    private void Notify()
    {
        foreach (var name in new[] { nameof(CanSend), nameof(CanEdit), nameof(CanConfirm), nameof(CanOpenRequest), nameof(Heading),
            nameof(Proposal), nameof(PlanCards), nameof(PlanText), nameof(IsEmpty), nameof(ConversationId), nameof(HistoryHeading),
            nameof(SendLabel), nameof(InputHint), nameof(HasMoreHistory), nameof(HasUncertainWrite), nameof(Suggestions), nameof(WelcomeDescription) }) OnPropertyChanged(name);
    }
    private void Apply(AiConversationResponse value)
    {
        conversation = value;
        selectingHistory = true;
        var summary = Conversations.FirstOrDefault(c => c.Id == value.Id);
        if (summary is null) { summary = new(value.Id, value.RequestId, value.Title, value.Version, DateTimeOffset.UtcNow); Conversations.Insert(0, summary); }
        else if (summary.Title != value.Title || summary.Version != value.Version)
        {
            var index = Conversations.IndexOf(summary);
            summary = summary with { Title = value.Title, Version = value.Version };
            Conversations[index] = summary;
        }
        SelectedConversation = summary;
        selectingHistory = false;
        Rebuild();
    }
    private void Rebuild()
    {
        var items = new List<AiConversationItem>();
        // Keep historical rows on the server, but show one current form at its original place.
        var cards = (conversation?.Cards ?? []).GroupBy(card => card.Kind switch
        {
            "DraftConfirmation" when card.ProposalId.HasValue => $"draft:{card.ProposalId}",
            "LocationConfirmation" when card.ProposalId.HasValue && card.Data.StopKey.HasValue => $"location:{card.ProposalId}:{card.Data.StopKey}",
            _ => "card:" + card.Id
        }).Select(group =>
        {
            var anchor = group.MinBy(card => card.Position)!;
            var current = group.OrderBy(card => card.Status == "Invalidated" ? 0 : 1)
                .ThenBy(card => card.ProposalVersion).ThenBy(card => card.Position).Last();
            return current with { AfterTurnSequence = anchor.AfterTurnSequence, Position = anchor.Position };
        }).ToArray();
        void AddCards(int after) => items.AddRange(cards.Where(c => c.AfterTurnSequence == after).OrderBy(c => c.Position)
            .Select(c => new AiInteractionItem("card:" + c.Id, new AiCardViewModel(c, this))));
        var turns = conversation?.Turns ?? [];
        bool IsRetry(AiTurnResponse turn) => turn.Details is { Source: "Retry", ParentTurnId: not null } &&
            turns.Any(parent => parent.Id == turn.Details.ParentTurnId && parent.Sequence < turn.Sequence && parent.UserText == turn.UserText);
        bool HasRetry(AiTurnResponse turn) => turns.Any(child => IsRetry(child) && child.Details!.ParentTurnId == turn.Id);
        AddCards(0);
        foreach (var t in turns)
        {
            if (!IsRetry(t)) items.Add(new AiMessageItem("user:" + t.ClientMessageId, "User", t.UserText));
            if (!string.IsNullOrEmpty(t.Answer)) items.Add(new AiMessageItem("assistant:" + t.Id, "Assistant", t.Answer));
            if (t.DraftAction is { Message.Length: > 0 } action && !(action.State == "NeedsInformation" && !string.IsNullOrEmpty(t.Answer)))
                items.Add(new AiMessageItem("draft-result:" + t.Id, "Assistant", action.Message));
            AddCards(t.Sequence);
            if (t.PlanAction is { } planReference && cards.Any(c => c.Id == planReference.CardId && c.Status == "Completed"))
                items.Add(new AiPlanReferenceItem("plan-reference:" + t.Id, new AsyncRelayCommand(() =>
                { ShowPlanRequested?.Invoke(planReference.CardId); return Task.CompletedTask; })));
            if (t.Status is "Failed" or "Interrupted" && !HasRetry(t))
            {
                var error = AiErrorPresentation.ForCode(t.ErrorCode ?? t.Status);
                var waitHint = t.Details?.RetryAfterSeconds is { } seconds ? $" Gemini đã trả thời gian chờ {seconds:0.#} giây tại phản hồi gần nhất." : "";
                var saved = cards.FirstOrDefault(card => card.AfterTurnSequence <= t.Sequence && card.Result is not null)?.Result;
                var chatMessage = error.Code == "IncompleteModelOutput"
                    ? "Gemini dừng khi xử lý lượt hội thoại này."
                    : error.Message;
                var retained = cards.Any(card => card.AfterTurnSequence == t.Sequence && card.Status != "Invalidated" &&
                    card.Kind == "DraftConfirmation");
                var message = saved is null ? error.Message + (retained ? " Bản xem trước đã được lưu trên thẻ; hãy kiểm tra thẻ hiện có." :
                    cards.Any(card => card.Kind == "CustomerChoice" && card.SelectedCustomerId.HasValue) ? " Lựa chọn khách đã được giữ." : "") :
                    $"Yêu cầu nháp {saved.RequestCode} đã được lưu. Lỗi của lượt hội thoại: {chatMessage}";
                items.Add(new AiErrorItem("turn-error:" + t.Id, message + waitHint, error.Code,
                    error.Retry ? "Kiểm tra và thử lại" : "Đọc lại trạng thái",
                    new AsyncRelayCommand(error.Retry ? () => RetryMessageAsync(t.ClientMessageId, t.UserText) : ReloadAsync)));
            }
            if (t.Details is { } details) items.Add(AiTurnInfoItem.Create(details));
        }
        if (pending is { } p && conversation?.Turns.Any(t => t.ClientMessageId == p.Id) != true &&
            !(p.RetryOfTurnId is { } parentId && turns.Any(t => t.Id == parentId && t.UserText == p.Text)))
            items.Add(new AiMessageItem("user:" + p.Id, "User", p.Text, IsBusy ? "Sending" : "Failed"));
        if (IsBusy || conversation?.IsProcessing == true)
            items.Add(new AiProgressItem("progress", conversation?.Turns.LastOrDefault(t => t.Status == "Processing")?.Action ?? workingText));
        if (localError is not null)
        {
            var scope = localError.Key["error:".Length..];
            var target = scope.StartsWith("message:", StringComparison.Ordinal) ? "user:" + scope["message:".Length..] : scope;
            var index = items.FindLastIndex(i => i.Key == target);
            if (index < 0) items.Add(localError); else items.Insert(index + 1, localError);
        }
        // Keep the collection and unchanged message instances stable while progress/cards update.
        for (var i = 0; i < items.Count; i++)
        {
            if (i >= Messages.Count) Messages.Add(items[i]);
            else if (!Equivalent(Messages[i], items[i])) Messages[i] = items[i];
        }
        while (Messages.Count > items.Count) Messages.RemoveAt(Messages.Count - 1);
        foreach (var item in Messages.OfType<AiInteractionItem>()) item.Card.RefreshCommands();
        Notify();
    }
    private static bool Equivalent(AiConversationItem a, AiConversationItem b) => (a, b) switch
    {
        (AiInteractionItem left, AiInteractionItem right) => left.Key == right.Key && left.Card.Value.Status == right.Card.Value.Status
            && left.Card.Value.ProposalVersion == right.Card.Value.ProposalVersion && left.Card.Value.Fingerprint == right.Card.Value.Fingerprint
            && left.Card.Value.Result == right.Card.Value.Result
            && System.Text.Json.JsonSerializer.Serialize(left.Card.Value.Data) == System.Text.Json.JsonSerializer.Serialize(right.Card.Value.Data),
        (AiErrorItem left, AiErrorItem right) => left.Key == right.Key && left.Text == right.Text && left.Code == right.Code,
        _ => a == b
    };
    private void ShowError(Exception error, string scope, bool reconcile = false)
    {
        var presentation = error switch
        {
            AuthenticationApiException apiError => apiError.Code is { } code ? AiErrorPresentation.ForCode(code) :
                apiError.StatusCode is { } statusCode ? AiErrorPresentation.ForStatus(statusCode) : AiErrorPresentation.ForCode("Network"),
            HttpRequestException => AiErrorPresentation.ForCode("Network"),
            OperationCanceledException => AiErrorPresentation.ForCode("Timeout"),
            _ => AiErrorPresentation.ForCode(null)
        };
        var retryMessage = !reconcile && presentation.Retry && scope.StartsWith("message:", StringComparison.Ordinal) ? pending : null;
        localError = new("error:" + scope, reconcile ? presentation.Message + " Đọc lại kết quả trước khi thao tác tiếp." : presentation.Message,
            presentation.Code, reconcile ? "Đọc lại kết quả" : retryMessage.HasValue ? "Kiểm tra và thử lại" : "Kiểm tra trạng thái",
            new AsyncRelayCommand(retryMessage is { } p ? () => RetryMessageAsync(p.Id, p.Text) : ReloadAsync));
        Rebuild();
    }
    public void ReportClientError(Exception error, Guid? cardId = null) => ShowError(error, cardId.HasValue ? "card:" + cardId : "client");
    private async Task RunAsync(Func<CancellationToken, Task> action, string scope = "conversation", bool reconcile = false)
    {
        if (IsBusy || disposed) return;
        var epoch = generation; IsBusy = true; localError = null; Rebuild();
        try { await action(lifetime.Token); }
        catch (Exception error) { if (epoch == generation) ShowError(error, scope, reconcile); }
        finally { if (epoch == generation) { IsBusy = false; Rebuild(); } }
    }
    private void LeaveConversation(bool clearSession)
    {
        if (conversation is { } current)
        {
            drafts[current.Id] = Input;
            if (pending is { } sent) pendingDrafts[current.Id] = sent;
        }
        generation++; lifetime.Cancel(); lifetime.Dispose(); lifetime = new();
        conversation = null; pending = null; localError = null; unknownWrite = false; IsBusy = false;
        selectingHistory = true; SelectedConversation = null; selectingHistory = false;
        Messages.Clear(); Input = ""; Status = "";
        if (clearSession) { drafts.Clear(); pendingDrafts.Clear(); cardCommands.Clear(); Conversations.Clear(); historyOffset = null; enabled = false; }
        Notify();
    }
    public async Task InitializeAsync()
    {
        var epoch = generation;
        await RunAsync(async ct =>
        {
            var capability = await api.CapabilityAsync(ct);
            if (epoch != generation) return;
            enabled = capability.Enabled;
            Status = capability.Message;
            await LoadHistoryPageAsync(0, epoch, ct);
            if (epoch != generation || Conversations.FirstOrDefault() is not { } latest) return;
            var opened = await api.GetAsync(latest.Id, ct);
            if (epoch != generation || opened.Id != latest.Id) return;
            Apply(opened);
            RestoreDraft(opened);
        });
        if (epoch == generation && conversation?.IsProcessing == true) _ = ObserveAsync(conversation.Id, epoch, lifetime.Token);
    }

    public Task MoreHistoryAsync() => historyOffset is { } offset
        ? RunAsync(ct => LoadHistoryPageAsync(offset, generation, ct)) : Task.CompletedTask;

    private async Task LoadHistoryPageAsync(int offset, int epoch, CancellationToken ct)
    {
        var page = await api.HistoryAsync(offset, ct);
        if (epoch != generation) return;
        foreach (var summary in page.Items)
            if (Conversations.All(c => c.Id != summary.Id)) Conversations.Add(summary);
        historyOffset = page.NextOffset;
    }

    public Task NewAsync()
    {
        if (disposed) return Task.CompletedTask;
        LeaveConversation(false);
        return RunAsync(async ct =>
        {
            var epoch = generation;
            var result = await api.StartAsync(new(), ct);
            if (epoch == generation) Apply(result);
        });
    }

    private async Task OpenHistoryAsync(AiConversationSummary selected)
    {
        LeaveConversation(false);
        selectingHistory = true;
        SelectedConversation = selected;
        selectingHistory = false;
        var epoch = generation;
        await RunAsync(async ct =>
        {
            var result = await api.GetAsync(selected.Id, ct);
            if (epoch != generation || result.Id != selected.Id) return;
            Apply(result);
            RestoreDraft(result);
        });
        if (epoch == generation && conversation?.IsProcessing == true) _ = ObserveAsync(conversation.Id, epoch, lifetime.Token);
    }

    private void RestoreDraft(AiConversationResponse value)
    {
        Input = drafts.GetValueOrDefault(value.Id) ?? "";
        if (pendingDrafts.TryGetValue(value.Id, out var sent))
        {
            if (value.Turns.Any(t => t.ClientMessageId == sent.Id)) pendingDrafts.Remove(value.Id);
            else { pending = sent; if (string.IsNullOrEmpty(Input)) Input = sent.Text; Rebuild(); }
        }
    }
    public Task ReloadAsync() => conversation is null && SelectedConversation is null ? InitializeAsync() : RunAsync(async ct =>
    {
        var id = conversation?.Id ?? SelectedConversation?.Id; if (id is null) return;
        var epoch = generation; var result = await api.GetAsync(id.Value, ct);
        if (epoch != generation || result.Id != id) return;
        var restore = conversation is null;
        unknownWrite = false; Apply(result);
        if (restore) RestoreDraft(result);
    });
    public async Task SendAsync()
    {
        if (!CanSend) return;
        var epoch = generation; var text = Input; var id = pending is { } last && last.Text == text ? last.Id : Guid.NewGuid();
        var retryOf = pending is { } previous && previous.Text == text ? previous.RetryOfTurnId : null;
        pending = (id, text, retryOf); Input = ""; workingText = "Đang gửi tin nhắn…";
        await RunAsync(async ct =>
        {
            var current = conversation;
            if (current is null)
            {
                current = await api.StartAsync(new(), ct);
                if (epoch != generation) return;
                Apply(current);
            }
            await SendCoreAsync(current.Id, id, text, epoch, ct, retryOf);
        }, "message:" + id);
        if (epoch == generation && pending is not null && string.IsNullOrEmpty(Input)) Input = text;
    }
    private async Task SendCoreAsync(Guid conversationId, Guid messageId, string text, int epoch, CancellationToken ct, Guid? retryOfTurnId = null)
    {
        using var observing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = ObserveAsync(conversationId, epoch, observing.Token);
        AiConversationResponse result;
        try { result = await api.ChatAsync(conversationId, new(messageId, conversation!.Version, text, retryOfTurnId), ct); }
        finally { observing.Cancel(); await progress; }
        if (epoch != generation || result.Id != conversationId) return;
        pending = null; pendingDrafts.Remove(conversationId); Apply(result);
    }
    private Task RetryMessageAsync(Guid message, string text) => RunAsync(async ct =>
    {
        if (conversation is null || unknownWrite) return;
        var epoch = generation; var current = await api.GetAsync(conversation.Id, ct);
        if (epoch != generation) return;
        Apply(current);
        var known = current.Turns.SingleOrDefault(t => t.ClientMessageId == message);
        // A delayed click on an older attempt reconciles the latest server result first.
        while (known is not null && current.Turns.FirstOrDefault(t => t.Details is { Source: "Retry" } &&
            t.Details.ParentTurnId == known.Id && t.Sequence > known.Sequence && t.UserText == known.UserText) is { } next)
            known = next;
        if (known?.Status is "Completed" or "Waiting") { pending = null; pendingDrafts.Remove(current.Id); Rebuild(); return; }
        if (current.IsProcessing) return;
        var retryId = known is null ? message : Guid.NewGuid();
        var retryOf = known?.Id ?? (pending is { } previous && previous.Id == message ? previous.RetryOfTurnId : null);
        pending = (retryId, text, retryOf); Rebuild();
        await SendCoreAsync(current.Id, retryId, text, epoch, ct, retryOf);
    }, "message:" + message);
    private async Task ObserveAsync(Guid id, int epoch, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(ct))
            {
                var current = await api.GetAsync(id, ct);
                if (epoch != generation || conversation?.Id != id) return;
                Apply(current);
                if (!IsBusy && !current.IsProcessing) return;
            }
        }
        catch (Exception) { /* The initiating operation owns error presentation. */ }
    }
    private Guid CardCommand(Guid card, string action, string discriminator = "")
    {
        var key = card + ":" + action + ":" + discriminator;
        if (!cardCommands.TryGetValue(key, out var id)) cardCommands[key] = id = Guid.NewGuid();
        return id;
    }
    public Task SelectCustomerAsync(Guid card, long customer) => PerformCardActionAsync(card,
        new(CardCommand(card, "SelectCustomer", customer.ToString()), "SelectCustomer", customer));
    public Task ChangeCardStateAsync(Guid card, string action) => PerformCardActionAsync(card, new(CardCommand(card, action), action));
    public async Task<bool> ApplyLocationAsync(Guid card, AiCardLocation location)
    {
        var succeeded = false;
        var revision = conversation?.Cards?.SingleOrDefault(c => c.Id == card)?.ProposalVersion?.ToString() ?? "";
        await PerformCardActionAsync(card, new(CardCommand(card, "ConfirmLocation", revision), "ConfirmLocation", Location: location), () => succeeded = true);
        return succeeded;
    }
    private Task PerformCardActionAsync(Guid card, AiCardAction input, Action? completed = null) => RunAsync(async ct =>
    {
        if (conversation is null || unknownWrite) return;
        var epoch = generation; var id = conversation.Id; workingText = "Đang ghi nhận lựa chọn…";
        using var observing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = ObserveAsync(id, epoch, observing.Token);
        AiConversationResponse result;
        try { result = await api.ActOnCardAsync(id, card, input, ct); }
        finally { observing.Cancel(); await progress; }
        if (epoch == generation) { Apply(result); completed?.Invoke(); }
    }, "card:" + card, true);
    public bool IsCurrentCard(AiCardResponse card) => conversation?.Cards?.Any(c => c.Id == card.Id && c.Status == "Pending" &&
        c.ProposalVersion == card.ProposalVersion && c.Fingerprint == card.Fingerprint) == true;
    public void RequestChanges(Guid card)
    {
        if (string.IsNullOrWhiteSpace(Input)) Input = "Tôi muốn chỉnh sửa đề xuất: ";
        FocusComposerRequested?.Invoke();
    }
    public void UseSuggestion(string text)
    {
        if (string.IsNullOrWhiteSpace(Input)) Input = text;
        FocusComposerRequested?.Invoke();
    }
    public Task SaveProposalAsync(CreateTransportRequestDraftRequest payload, Guid expectedProposal, long expectedVersion) => RunAsync(async ct =>
    {
        if (conversation is null || Proposal?.Id != expectedProposal || Proposal.Version != expectedVersion)
            throw new AuthenticationApiException("Đề xuất đã thay đổi.", System.Net.HttpStatusCode.Conflict);
        var epoch = generation; var result = await api.EditAsync(conversation.Id, new(expectedVersion, payload), ct);
        if (epoch == generation) Apply(result);
    });
    public Task ConfirmAsync() => conversation?.Cards?.LastOrDefault(c => c.Kind == "DraftConfirmation" && c.Status == "Pending") is { } card
        ? ConfirmAsync(card.Id) : Task.CompletedTask;
    public Task ConfirmAsync(Guid cardId) => RunAsync(async ct =>
    {
        if (conversation is null || unknownWrite) return;
        var card = conversation.Cards?.SingleOrDefault(c => c.Id == cardId && c.Kind == "DraftConfirmation" && c.Status == "Pending");
        if (card?.Data.Proposal is not { } p || !p.Validation.CanCreateDraft) return;
        var epoch = generation; var id = conversation.Id;
        unknownWrite = true; workingText = "Đang lưu yêu cầu nháp…"; Rebuild();
        var receipt = await api.ConfirmAsync(id, new(p.Id, p.Id, p.Version, p.Fingerprint, cardId), ct);
        if (epoch != generation) return;
        // The actual receipt, independent of Gemini, is sufficient evidence to show the result.
        var known = conversation with
        {
            Proposal = p with { Status = "Created", RequestId = receipt.RequestId, RequestCode = receipt.RequestCode },
            Cards = conversation.Cards!.Select(c => c.Id == cardId ? c with { Status = "Completed", Result = receipt } : c).ToArray()
        };
        unknownWrite = false; Apply(known);
        var refreshed = await api.GetAsync(id, ct); if (epoch == generation) Apply(refreshed);
    }, "card:" + cardId, true);
    public void Reset() { if (!disposed) LeaveConversation(true); }
    public void Dispose() { if (disposed) return; Reset(); disposed = true; lifetime.Dispose(); }
}
