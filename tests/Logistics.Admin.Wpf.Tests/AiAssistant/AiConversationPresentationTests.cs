using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using System.IO;
using System.Reflection;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Request Map WPF window")]
public sealed partial class AiConversationPresentationTests
{
    private static Task Sta(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () => { try { await action(); done.TrySetResult(); } catch (Exception e) { done.TrySetException(e); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(35));
    }
    private static Window Show(FrameworkElement content, double width = 420, double height = 820)
    {
        var window = new Window { Content = content, Width = width, Height = height, WindowStyle = WindowStyle.None, ShowInTaskbar = false };
        window.Show(); window.UpdateLayout(); return window;
    }
    private static async Task Layout() { await Dispatcher.Yield(DispatcherPriority.Loaded); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        { var child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var nested in Tree(child)) yield return nested; }
    }
    private static void Capture(FrameworkElement panel, string name) { _ = panel; _ = name; }
    [Theory]
    [InlineData(360, 760, false)]
    [InlineData(520, 980, true)]
    public Task ActualPanelRendersLongConversationTablesPendingAndCreatedCards(double width, double height, bool created) => Sta(async () =>
    {
        var api = new ChatApi(Sample(created)); using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        var panel = new AiAssistantPanel(vm); var window = Show(panel, width, height);
        try
        {
            await Layout();
            var scroll = (ScrollViewer)panel.FindName("TranscriptScroll");
            scroll.ScrollToTop(); await Layout(); Capture(panel, $"conversation-{width}-history");
            Assert.True(panel.ActualWidth <= width); Assert.True(panel.DesiredSize.Width <= width);
            Assert.NotEmpty(Tree(panel).OfType<SafeChatMarkdown>());
            Assert.Contains(vm.Timeline, m => m is AiInteractionItem { Card.Kind: "TransportPlan" });
            scroll.ScrollToEnd(); await Layout();
            var visibleButtons = Tree(panel).OfType<Button>().Where(b => b.IsVisible).ToArray();
            if (created)
            {
                Assert.Contains(visibleButtons, b => Equals(b.Content, "Mở yêu cầu"));
                Assert.DoesNotContain(visibleButtons, b => Equals(b.Content, "Xác nhận tạo nháp"));
                long? opened = null; vm.OpenRequestRequested = id => opened = id;
                var open = visibleButtons.Single(b => Equals(b.Content, "Mở yêu cầu"));
                ((IInvokeProvider)new ButtonAutomationPeer(open).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => opened.HasValue);
                Assert.Equal(9, opened);
            }
            else
            {
                Assert.Contains(visibleButtons, b => Equals(b.Content, "Xác nhận tạo nháp"));
                Assert.DoesNotContain(visibleButtons, b => Equals(b.Content, "Mở yêu cầu"));
            }
            var composer = (TextBox)panel.FindName("Composer");
            Assert.True(composer.TranslatePoint(new(), panel).Y > height / 2);
            Capture(panel, $"conversation-{width}-{(created ? "created" : "confirm")}");
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task EmptyConversationShowsGreetingAndContextSuggestionsWithoutBusinessButtons() => Sta(async () =>
    {
        var api = new ChatApi(new(Guid.NewGuid(), null, null, "Cuộc trao đổi mới", 1, false, [], null, Cards: []));
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        var panel = new AiAssistantPanel(vm); var window = Show(panel, 360, 760);
        try
        {
            await Layout(); Assert.True(vm.IsEmpty);
            var buttons = Tree(panel).OfType<Button>().Where(b => b.IsVisible).ToArray();
            Assert.Contains(buttons, b => Equals(b.Content, "Soạn yêu cầu vận chuyển mới"));
            Assert.DoesNotContain(buttons, b => Equals(b.Content, "Xác nhận tạo nháp") || Equals(b.Content, "Mở yêu cầu"));
            vm.Input = "Nội dung Admin đang nhập";
            buttons.Single(b => Equals(b.Content, "Soạn yêu cầu vận chuyển mới")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Nội dung Admin đang nhập", vm.Input); Assert.Empty(api.ChatInputs);
            Capture(panel, "conversation-360-welcome");
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task TurnDiagnosticsAreCollapsedReadOnlyAndWaitingIsNotAnError() => Sta(async () =>
    {
        var turn = Guid.NewGuid(); var attempt = new AiAttemptDetails(Guid.NewGuid(), 1, Guid.NewGuid(), 1, DateTimeOffset.UtcNow, 200, "Completed", "Completed", 18, null);
        var detail = new AiTurnDetails(turn, "Message", null, null, 1, 1, 0, 1, "AwaitingCustomer", 123, 17, null, [attempt]);
        var api = new ChatApi(new(Guid.NewGuid(), null, null, "Soạn yêu cầu", 1, false,
            [new(turn, Guid.NewGuid(), 1, "Soạn yêu cầu vận chuyển mới", "Bạn chọn đúng khách trên thẻ để tiếp tục.", "Waiting", null, DateTimeOffset.UtcNow, Details: detail)], null));
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync(); var panel = new AiAssistantPanel(vm); var window = Show(panel, 390, 760);
        try
        {
            await Layout();
            var expander = Tree(panel).OfType<Expander>().Single(e => Equals(e.Header, "Chi tiết lượt xử lý")); Assert.False(expander.IsExpanded);
            Assert.DoesNotContain(vm.Messages, m => m is AiErrorItem or AiProgressItem);
            expander.IsExpanded = true; await Layout();
            var text = Tree(expander).OfType<TextBox>().Single(); Assert.True(text.IsReadOnly); Assert.Contains(turn.ToString(), text.Text);
            Assert.Contains("Chờ chọn khách", text.Text); Assert.Contains("HTTP: 1", text.Text); Capture(panel, "optimized-turn-details-390");
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task MarkdownIsReadOnlyAndWideTablesScrollInsideTheMessage() => Sta(async () =>
    {
        var renderer = new SafeChatMarkdown { Background = Brushes.White, Text = "# Phương án\n- **Dữ liệu backend**\n\n| A | B | C | D | E |\n|---|---|---|---|---|\n| 1 | 2 | 3 | 4 | 5 |\n[ghi dữ liệu](javascript:alert(1))\n<Button Content='Xác nhận'/>\n<script>send()</script>" };
        var surface = new Border { Background = Brushes.White, Child = renderer };
        var window = Show(surface, 330, 600);
        try
        {
            await Layout();
            Assert.Empty(Tree(renderer).OfType<Button>()); Assert.Empty(Tree(renderer).OfType<WebBrowser>());
            Assert.Empty(Tree(renderer).OfType<TextBlock>().SelectMany(t => t.Inlines.OfType<Hyperlink>()));
            Assert.Contains(Tree(renderer).OfType<TextBlock>(), t => t.FontSize == 17 && new TextRange(t.ContentStart, t.ContentEnd).Text.Trim() == "Phương án");
            Assert.Contains(Tree(renderer).OfType<ScrollViewer>(), s => s.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto && s.ScrollableWidth > 0);
            Assert.True(renderer.ActualWidth <= 330); Capture(surface, "markdown-safe-table-330");
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task EnterSendsShiftEnterStaysMultilineAndImeEnterDoesNotSend() => Sta(async () =>
    {
        var api = new ChatApi(new(Guid.NewGuid(), null, null, "Tạo mới", 1, false, [], null));
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        var panel = new AiAssistantPanel(vm); var window = Show(panel);
        try
        {
            await Layout(); var composer = (TextBox)panel.FindName("Composer"); composer.Focus();
            vm.Input = "Lời nhắn nhiều dòng\nDòng thứ hai"; await Layout();
            Assert.True(composer.AcceptsReturn); Assert.False(AiAssistantPanel.ShouldSend(Key.Enter, ModifierKeys.Shift, false));
            var composition = new TextComposition(InputManager.Current, composer, "gõ tiếng Việt");
            composer.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition) { RoutedEvent = TextCompositionManager.PreviewTextInputStartEvent });
            RaiseEnter(composer); Assert.Empty(api.ChatInputs);
            composer.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition) { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
            RaiseEnter(composer);
            await api.ChatSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !vm.IsBusy);
            Assert.Equal("Lời nhắn nhiều dòng\nDòng thứ hai", Assert.Single(api.ChatInputs).Text);
            vm.Input = "   "; Assert.False(vm.CanSend);
            vm.Input = new string('x', 8001); Assert.False(vm.CanSend);
        }
        finally { window.Close(); }
    });
    private static void RaiseEnter(TextBox composer) => composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
        PresentationSource.FromVisual(composer), Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(6);
        while (!condition() && DateTime.UtcNow < end) await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.True(condition());
    }
    [Fact]
    public Task ReadingOldMessagesPreservesScrollAndOffersJumpToNewContent() => Sta(async () =>
    {
        var initial = Sample(false) with { Cards = [], Proposal = null,
            Turns = Enumerable.Range(1, 35).Select(i => new AiTurnResponse(Guid.NewGuid(), Guid.NewGuid(), i,
                $"Tin nhắn mẫu {i}", "Thông tin được giữ trong đúng cuộc trao đổi.\nBạn có thể tiếp tục làm rõ phương án.", "Completed", null, DateTimeOffset.UtcNow)).ToArray() };
        var api = new ChatApi(initial); using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        var panel = new AiAssistantPanel(vm); var window = Show(panel, 390, 760);
        try
        {
            await Layout(); var scroll = (ScrollViewer)panel.FindName("TranscriptScroll"); scroll.ScrollToTop(); await Layout();
            vm.Input = "Bản đang soạn không được xóa";
            api.Current = initial with { Turns = initial.Turns.Append(new(Guid.NewGuid(), Guid.NewGuid(), 36, "Tin mới", "Kết quả mới", "Completed", null, DateTimeOffset.UtcNow)).ToArray() };
            await vm.ReloadAsync(); await Layout();
            Assert.Equal("Bản đang soạn không được xóa", vm.Input); Assert.True(scroll.VerticalOffset < 25);
            var jump = (Button)panel.FindName("NewMessagesButton"); Assert.Equal(Visibility.Visible, jump.Visibility);
            jump.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Layout();
            Assert.True(scroll.ScrollableHeight - scroll.VerticalOffset <= 25); Assert.Equal(Visibility.Collapsed, jump.Visibility);
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task RendersReturnedDraftCardAndSafeArgumentDetails() => Sta(async () =>
    {
        var response = Sample(false);
        var issue = new AiToolArgumentIssue("$.payload.stops[0].latitude", "Số JSON có tối đa 6 chữ số thập phân.", "DecimalPrecision");
        var turn = response.Turns[^1];
        var details = new AiTurnDetails(turn.Id, "Message", null, null, 3, 3, 0, 4, "AwaitingLocation", null, null, null, [],
            [new("prepare_request_draft", 1, "Failed", "InvalidArguments", 2, issue)]);
        var source = response.Cards!.Single(card => card.Kind == "DraftConfirmation");
        var action = new AiVerifiedDraftAction("AwaitingLocation", source.ProposalId!.Value, source.ProposalVersion!.Value, source.Fingerprint!, source.Id);
        response = response with { Turns = response.Turns.Take(response.Turns.Count - 1)
            .Append(turn with { Details = details, Answer = null, DraftAction = action }).ToArray() };
        using var vm = new AiAssistantViewModel(new ChatApi(response));
        await vm.InitializeAsync();
        var draft = Assert.Single(vm.Timeline.OfType<AiInteractionItem>(), item => item.Card.Kind == "DraftConfirmation");
        Assert.Equal(response.Proposal!.Fingerprint, draft.Card.Value.Fingerprint);
        Assert.Contains(vm.Timeline.OfType<AiTurnInfoItem>(), item => item.Text.Contains(issue.Path) && item.Text.Contains(issue.Expected));

        var panel = new AiAssistantPanel(vm);
        var window = Show(panel);
        try
        {
            await Layout();
            Assert.Contains(Tree(panel).OfType<TextBlock>(), text => text.Text == draft.Card.Title && text.IsVisible);
            Assert.Contains(vm.Timeline.OfType<AiMessageItem>(), item => item.Text == action.Message);
            Capture(panel, "prepare-draft-result-420");
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ContactFindingsAndChatFailureKeepTheirOwnCardState() => Sta(async () =>
    {
        var original = Sample(false);
        var proposal = original.Proposal!;
        var invalid = proposal with
        {
            Validation = proposal.Validation with
            {
                CanCreateDraft = false,
                Issues = [
                    new("Stops[0].ContactName", "Missing", "Vui lòng nhập người liên hệ."),
                    new("Stops[0].ContactName", "Missing", "Vui lòng nhập người liên hệ."),
                    new("Stops[2].ContactName", "Missing", "Vui lòng nhập người liên hệ.")]
            }
        };
        var response = original with { Proposal = invalid, Cards = original.Cards!.Select(card => card.Kind == "DraftConfirmation"
            ? card with { Data = card.Data with { Proposal = invalid } } : card).ToArray() };
        var api = new ChatApi(response);
        using var vm = new AiAssistantViewModel(api);
        await vm.InitializeAsync();
        var draft = Assert.Single(vm.Timeline.OfType<AiInteractionItem>(), item => item.Card.Kind == "DraftConfirmation").Card;
        Assert.False(draft.ShowConfirm);
        Assert.False(draft.Confirm.CanExecute(null));
        Assert.Single(draft.ProposalDetails.Split('\n'), line => line.Contains("Điểm lấy 1 – Người liên hệ"));
        Assert.Contains("Điểm giao 1 – Người liên hệ", draft.ProposalDetails);

        var created = Sample(true);
        var previous = created.Turns[^1];
        api.Current = created with { Id = response.Id, Turns = created.Turns.Append(previous with
        {
            Id = Guid.NewGuid(), ClientMessageId = Guid.NewGuid(), Sequence = previous.Sequence + 1,
            UserText = "Chat tiếp", Answer = null, Status = "Failed", ErrorCode = "IncompleteModelOutput"
        }).ToArray() };
        await vm.ReloadAsync();
        Assert.Contains(vm.Timeline.OfType<AiInteractionItem>(), item => item.Card.HasResult);
        var error = Assert.Single(vm.Timeline.OfType<AiErrorItem>());
        Assert.Contains("REQ000009 đã được lưu", error.Text);
        Assert.Contains("Lỗi của lượt hội thoại", error.Text);
    });

    [Fact]
    public void TurnDetailsShowsFailedAttemptAndItsOwnProviderUsage()
    {
        var attempt = new AiAttemptDetails(Guid.NewGuid(), 3, Guid.NewGuid(), 1, null, 200, "Failed",
            "IncompleteModelOutput", 125, null, 5000, 11, ThoughtTokens: 200,
            ProviderResponse: new(4096, "ProviderToolCallStopped", 1, 0, "MALFORMED_FUNCTION_CALL", true, ResponseMode: "StructuredJson"));
        var details = new AiTurnDetails(Guid.NewGuid(), "Action:SelectCustomer", null, null, 3, 3, 0, 2,
            "IncompleteModelOutput", 14748, 39, null, [attempt]);
        var text = AiTurnInfoItem.Create(details).Text;
        Assert.Contains("Model 3, HTTP 1: 200 · IncompleteModelOutput", text);
        Assert.Contains("Gemini (JSON có cấu trúc)", text);
        Assert.Contains("finishReason MALFORMED_FUNCTION_CALL", text);
        Assert.Contains("Token lần gọi: vào 5000, ra 11", text);
        Assert.Contains("thinking 200", text);
        Assert.Contains("maxOutputTokens 4096", text);
    }

    [Fact]
    public Task HistorySelectionLoadsBothContextsImmediatelyWithoutLosingDraft() => Sta(async () =>
    {
        var first = Sample(false) with { Cards = [], Proposal = null };
        var second = first with
        {
            Id = Guid.NewGuid(), RequestId = 42, RequestVersion = 3, Title = "Phân tích REQ-000042",
            Turns = [new(Guid.NewGuid(), Guid.NewGuid(), 1, "Yêu cầu REQ-000042 còn thiếu thông tin gì?",
                "Hồ sơ REQ-000042 chưa có giờ giao mong muốn. Giờ giao cần trao đổi thêm với khách.", "Completed", null, DateTimeOffset.UtcNow)]
        };
        var api = new ChatApi(first); api.Saved.Add(second.Id, second);
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync(); vm.Input = "Nháp riêng cuộc một";
        vm.SelectedConversation = vm.Conversations.Single(c => c.Id == second.Id);
        await Until(() => vm.ConversationId == second.Id && !vm.IsBusy); Assert.Equal("", vm.Input);
        vm.SelectedConversation = vm.Conversations.Single(c => c.Id == first.Id);
        await Until(() => vm.ConversationId == first.Id && !vm.IsBusy); Assert.Equal("Nháp riêng cuộc một", vm.Input);
        Assert.Equal(0, api.Starts);
        vm.SelectedConversation = vm.Conversations.Single(c => c.Id == second.Id);
        await Until(() => vm.ConversationId == second.Id && !vm.IsBusy);
        Assert.Contains("REQ-000042", vm.Heading);
        Assert.Equal(second.Turns.Single().UserText, Assert.Single(vm.Messages.OfType<AiMessageItem>(), m => m.Role == "User").Text);
        var panel = new AiAssistantPanel(vm);
        var window = Show(panel);
        try
        {
            Tree(panel).OfType<Expander>().First(e => e.Header is string text && text.StartsWith("Lịch sử", StringComparison.Ordinal)).IsExpanded = true;
            await Layout();
            var history = Tree(panel).OfType<ListBox>().Single();
            Assert.Equal(2, history.Items.Count);
            Assert.Equal(second.Id, ((AiConversationSummary)history.SelectedItem).Id);
            Capture(panel, "unified-history-linked-420");
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task SwitchingHistoryWhileAMessageIsInFlightKeepsLateReplyInItsOriginalConversation() => Sta(async () =>
    {
        var first = Sample(false) with { Cards = [], Proposal = null };
        var second = first with { Id = Guid.NewGuid(), RequestId = 42, RequestVersion = 3, Title = "Phân tích REQ-000042", Turns = [] };
        var api = new ChatApi(first) { ChatGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        api.Saved.Add(second.Id, second);
        using var vm = new AiAssistantViewModel(api);
        await vm.InitializeAsync();
        vm.Input = "Tin đang gửi trong cuộc một";
        var sending = vm.SendAsync();
        await api.ChatSeen.Task;
        vm.Input = "Nội dung nhập riêng ở cuộc một";
        vm.SelectedConversation = vm.Conversations.Single(c => c.Id == second.Id);
        await Until(() => vm.ConversationId == second.Id && !vm.IsBusy);
        vm.Input = "Nội dung nhập riêng ở cuộc hai";
        var message = Assert.Single(api.ChatInputs);
        var turn = new AiTurnResponse(Guid.NewGuid(), message.ClientMessageId, first.Turns.Count + 1, message.Text,
            "Phản hồi đến muộn của cuộc một", "Completed", null, DateTimeOffset.UtcNow);
        var completed = first with { Turns = first.Turns.Append(turn).ToArray() };
        api.Saved[first.Id] = completed;
        api.ChatGate.SetResult(completed);
        await sending;
        Assert.Equal(second.Id, vm.ConversationId);
        Assert.Empty(vm.Messages);
        Assert.Equal("Nội dung nhập riêng ở cuộc hai", vm.Input);
        vm.SelectedConversation = vm.Conversations.Single(c => c.Id == first.Id);
        await Until(() => vm.ConversationId == first.Id && !vm.IsBusy);
        Assert.Equal("Nội dung nhập riêng ở cuộc một", vm.Input);
        Assert.Contains(vm.Messages.OfType<AiMessageItem>(), item => item.Text == turn.Answer);
    });

    [Fact]
    public Task LocationCardUsesSinglePointPickerAndDiscardsLateSelections() => Sta(async () =>
    {
        var initial = Sample(false); var api = new ChatApi(initial); using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        var card = initial.Cards!.Single(c => c.Kind == "LocationConfirmation");
        var transport = DispatchProxy.Create<ITransportRequestApiClient, MapTransport>(); var probe = (MapTransport)(object)transport;
        var picker = new MapPicker(async (request, apply) =>
        {
            var seed = Assert.Single(request.Stops);
            Assert.Equal(card.Data.StopKey, request.SelectedClientKey);
            Assert.Equal(card.Data.Stop!.Address, seed.Address);
            Assert.Equal("10.77", seed.LatitudeText);
            Assert.Equal("106.69", seed.LongitudeText);
            Assert.False(seed.HasCurrentConfirmation);
            Assert.Equal(0, probe.Calls);
            var selection = new RequestLocationsSelection(request.ContextVersion, [new(request.Stops[0].ClientKey, "Kho mẫu mới", 10.78m, 106.70m, request.ContextVersion, true, true)]);
            var result = await apply(selection, CancellationToken.None); Assert.Equal(LocationSelectionStatus.Applied, result.Status);
        });
        var panel = new AiAssistantPanel(vm, picker, transport); var window = Show(panel);
        try
        {
            await vm.PickLocationRequested!(card);
            Assert.Equal(1, probe.Calls); Assert.Equal(card.Data.StopKey, Assert.Single(api.Actions).Location!.ClientKey);
            Assert.Equal("fixture-map-receipt", api.Actions[0].Location!.ConfirmationToken);
            api.Current = initial; await vm.ReloadAsync();
            picker.Run = async (request, apply) =>
            {
                api.Current = initial with { Cards = initial.Cards!.Select(c => c with { Status = "Invalidated" }).ToArray() };
                await vm.ReloadAsync();
                var result = await apply(new(request.ContextVersion, [new(request.Stops[0].ClientKey, "Kết quả muộn", 10.79m, 106.71m, request.ContextVersion, true, true)]), CancellationToken.None);
                Assert.Equal(LocationSelectionStatus.Stale, result.Status);
            };
            await vm.PickLocationRequested!(card); Assert.Equal(1, probe.Calls); Assert.Single(api.Actions);
        }
        finally { window.Close(); }
    });
    public class MapTransport : DispatchProxy
    {
        public int Calls;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ITransportRequestApiClient.ConfirmLocationAsync)) throw new NotSupportedException();
            Calls++; return Task.FromResult(new RequestLocationConfirmationResponse("fixture-map-receipt", true));
        }
    }
    private sealed class MapPicker(Func<RequestStopLocationRequest, Func<RequestLocationsSelection, CancellationToken, Task<LocationSelectionOutcome>>, Task> run) : IRequestStopLocationPicker
    {
        public Func<RequestStopLocationRequest, Func<RequestLocationsSelection, CancellationToken, Task<LocationSelectionOutcome>>, Task> Run = run;
        public async Task<RequestLocationsSelection?> PickAsync(RequestStopLocationRequest request, Window owner,
            Func<RequestLocationsSelection, CancellationToken, Task<LocationSelectionOutcome>> apply, CancellationToken ct = default)
        { await Run(request, apply); return null; }
    }
    private sealed class ChatApi(AiConversationResponse initial) : IAiAssistantApiClient
    {
        public AiConversationResponse Current = initial;
        public Dictionary<Guid, AiConversationResponse> Saved = new() { [initial.Id] = initial };
        public List<AiChatInput> ChatInputs = []; public List<AiCardAction> Actions = [];
        public TaskCompletionSource ChatSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AiConversationResponse>? ChatGate;
        public Task<AiCapability> CapabilityAsync(CancellationToken ct) => Task.FromResult(new AiCapability(true, "Dữ liệu mô phỏng để kiểm tra giao diện"));
        public int Starts;
        public Task<AiConversationHistoryPage> HistoryAsync(int offset, CancellationToken ct) => Task.FromResult(new AiConversationHistoryPage(
            Saved.Values.Select(c => new AiConversationSummary(c.Id, c.RequestId, c.Title, c.Version, DateTimeOffset.UtcNow)).ToArray(), null));
        public Task<AiConversationResponse> StartAsync(StartAiConversation input, CancellationToken ct) { Starts++; return Task.FromResult(Current); }
        public Task<AiConversationResponse> GetAsync(Guid id, CancellationToken ct)
        { if (Current.Id != id) Current = Saved[id]; return Task.FromResult(Current); }
        public Task<AiConversationResponse> ChatAsync(Guid id, AiChatInput input, CancellationToken ct)
        {
            ChatInputs.Add(input); ChatSeen.TrySetResult();
            if (ChatGate is not null) return ChatGate.Task;
            Current = Current with { Turns = Current.Turns.Append(new(Guid.NewGuid(), input.ClientMessageId, Current.Turns.Count + 1, input.Text, "Đã nhận thông tin để tiếp tục hỏi dữ liệu còn thiếu.", "Completed", null, DateTimeOffset.UtcNow)).ToArray() };
            return Task.FromResult(Current);
        }
        public Task<AiConversationResponse> ActOnCardAsync(Guid id, Guid cardId, AiCardAction input, CancellationToken ct)
        { Actions.Add(input); Current = Current with { Cards = Current.Cards!.Select(c => c.Id == cardId ? c with { Status = "Completed" } : c).ToArray() }; return Task.FromResult(Current); }
        public Task<AiConversationResponse> EditAsync(Guid id, AiEditProposal input, CancellationToken ct) => throw new NotSupportedException();
        public Task<AiDraftResult> ConfirmAsync(Guid id, AiConfirmDraft input, CancellationToken ct) => throw new NotSupportedException();
    }
    private static AiConversationResponse Sample(bool created)
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var d = Guid.NewGuid();
        var start = new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.FromHours(7));
        var payload = new CreateTransportRequestDraftRequest { CustomerId = 1, RequestedPickupAt = start, RequestedDeliveryAt = start.AddHours(2),
            Stops = [new() { ClientKey = a, StopType = "PICKUP", SequenceNumber = 1, ContactName = "Đầu mối kho A", ContactPhone = "0901234567", Address = "Kho mẫu A · Quận 1", Latitude = 10.77m, Longitude = 106.69m },
                new() { ClientKey = b, StopType = "PICKUP", SequenceNumber = 2, ContactName = "Đầu mối kho B", ContactPhone = "0901234568", Address = "Kho mẫu B · Quận 4", Latitude = 10.76m, Longitude = 106.70m },
                new() { ClientKey = d, StopType = "DELIVERY", SequenceNumber = 3, ContactName = "Người nhận mẫu", ContactPhone = "0901234569", Address = "Điểm giao mẫu · Quận 7", Latitude = 10.73m, Longitude = 106.72m }],
            CargoLots = [new() { CargoName = "Thùng hàng mẫu", Unit = "Thùng", Quantity = 20, WeightKg = 700, VolumeM3 = 2, PickupStopKey = a, DeliveryStopKey = d },
                new() { CargoName = "Kiện thiết bị mẫu", Unit = "Kiện", Quantity = 4, WeightKg = 200, VolumeM3 = 1, PickupStopKey = b, DeliveryStopKey = d }] };
        var customer = new AiCustomerOption(1, "CUS-MAU-001", "Công ty Mẫu An Tín", "Business", true);
        var proposal = new AiProposalResponse(Guid.NewGuid(), 2, new string('A', 64), payload, new(true, false, [], ["Hai điểm lấy chưa xác nhận trên bản đồ."], customer), null,
            created ? "Created" : "Prepared", created ? 9 : null, created ? "REQ000009" : null, created ? start : null);
        var baseline = new PlanningResult("Calculated", "sample-original", [], [], [], "Fixture", 1200, 4800, 1800, start, start.AddMinutes(100), start.AddMinutes(130), start.AddHours(2), -1200);
        var plan = baseline with { Basis = "sample-trial", StartAt = start.AddHours(1), CompletionAt = start.AddMinutes(160), OccupiedUntil = start.AddMinutes(190), DeliveryDifferenceSeconds = 2400 };
        // The coordinates are being reviewed in v2; the earlier v1 calculation stays visible only as invalidated history.
        var trial = new AiTimePlan(Guid.NewGuid(), "Trial", "Proposal", 1, new string('B', 64), start, start.AddHours(2), new(start.AddHours(1)), baseline, plan, 3600, 2400, start,
            ["Chưa kiểm xe, tài xế và ca; đây là phương án thử, chưa được khách đồng ý."]);
        var turns = new[] { new AiTurnResponse(Guid.NewGuid(), Guid.NewGuid(), 1, "Tìm khách An Tín để gửi hàng ngày 26/12.", "Mình tìm thấy hai khách gần tên. Bạn chọn đúng mã trong thẻ bên dưới nhé.", "Completed", null, start),
            new AiTurnResponse(Guid.NewGuid(), Guid.NewGuid(), 2, "Khách CUS-MAU-001. Lấy hai kho, giao một điểm. Thử lấy muộn hơn một giờ.", "### So sánh thời gian\n| Phương án | Hoàn tất | So với giờ khách |\n|---|---|---|\n| Theo dữ liệu gốc | 09:40 | Sớm 20 phút |\n| Thử lấy 09:00 | 10:40 | Muộn 40 phút |\n\n**Giờ thử chưa được khách đồng ý.** Các kết quả này chưa đặt lịch hay phân công xe.", "Completed", null, start),
            new AiTurnResponse(Guid.NewGuid(), Guid.NewGuid(), 3, "Tạo nháp với phương án ban đầu, chưa gửi duyệt.", "Bạn kiểm tra đầy đủ khách, điểm và lô hàng trong thẻ. Chỉ khi bạn xác nhận mình mới tạo bản nháp.", "Completed", null, start) };
        var cards = new[] { new AiCardResponse(Guid.NewGuid(),1,1,"CustomerChoice","Completed",null,null,null,new(Customers:[customer,customer with { Id=2,Code="CUS-MAU-002",Name="Khách mẫu An Tín" }]),null,start,1),
            new AiCardResponse(Guid.NewGuid(),2,2,"LocationConfirmation",created?"Invalidated":"Pending",proposal.Id,2,proposal.Fingerprint,new(StopKey:a,Stop:payload.Stops[0]),null,start),
            new AiCardResponse(trial.Id,2,3,"TransportPlan","Invalidated",proposal.Id,1,trial.SourceFingerprint,new(Plan:trial),null,start),
            new AiCardResponse(Guid.NewGuid(),3,4,"DraftConfirmation",created?"Completed":"Pending",proposal.Id,2,proposal.Fingerprint,new(Proposal:proposal),created?new(9,"REQ000009","DRAFT"):null,start) };
        return new(Guid.NewGuid(),null,null,"Gửi hàng ngày 26/12 · An Tín",7,false,turns,proposal,Cards:cards);
    }
}

public sealed partial class AiConversationPresentationTests
{
    [Fact]
    public void TurnDetailsDistinguishesSameSchemaCorrectionFromStructuredRecoveryAndCustomerState()
    {
        var request = new AiProviderRequestDetails("gemini-diag-v1", "build-fixture", new string('A', 64), "Correction",
            ["search_customers"], 3, 0, 0, 0, 0, 0, 0, new(false, false, false, false));
        var response = new AiProviderResponseDetails(4096, "ProviderToolCallStopped", FinishReason: "MALFORMED_FUNCTION_CALL")
            { Request = request, FinishMessageToolHint = "search_customers" };
        var details = new AiTurnDetails(Guid.NewGuid(), "Retry", null, null, 1, 1, 0, 0, "IncompleteModelOutput", null, null, null,
            [new(Guid.NewGuid(), 1, Guid.NewGuid(), 1, null, 200, "Failed", "IncompleteModelOutput", 10, null, ProviderResponse: response)]);
        var text = AiTurnInfoItem.Create(details).Text;
        Assert.Contains("gemini-diag-v1", text); Assert.Contains("bước Correction", text);
        Assert.Contains("Khách đã chọn: không", text); Assert.Contains("search_customers (gợi ý", text);
        Assert.Contains("Schema AAAAAAAAAAAA", text); Assert.Contains("call/response 0/0", text);
    }
}

public sealed partial class AiConversationPresentationTests
{
    [Fact]
    public Task ThreeMapCardsChangeTheirBadgesWithoutAppendingAnotherForm() => Sta(async () =>
    {
        var source = Sample(false); var prototype = source.Cards!.Single(k => k.Kind == "LocationConfirmation");
        var points = source.Proposal!.Payload.Stops.Select((stop, i) => prototype with
        {
            Id = Guid.NewGuid(), Position = i + 1, AfterTurnSequence = 0, Status = "Pending",
            Data = new(StopKey: stop.ClientKey, Stop: stop)
        }).ToArray();
        var draft = source.Cards!.Single(k => k.Kind == "DraftConfirmation") with { Position = 4, AfterTurnSequence = 0 };
        var api = new ChatApi(source with { Turns = [], Cards = points.Append(draft).ToArray() });
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        var panel = new AiAssistantPanel(vm); var window = Show(panel, 460, 980);
        try
        {
            await Layout(); Capture(panel, "location-cards-waiting");
            for (var i = 0; i < points.Length; i++)
            {
                var point = points[i];
                Assert.True(await vm.ApplyLocationAsync(point.Id, new(point.Data.StopKey!.Value, point.Data.Stop!.Address, 10.78m, 106.7m, "fixture-receipt")));
                var cards = vm.Messages.OfType<AiInteractionItem>().ToArray();
                Assert.Equal(4, cards.Length);
                Assert.Equal(points.Select(p => p.Id), cards.Where(k => k.Card.Kind == "LocationConfirmation").Select(k => k.Card.Value.Id));
                Assert.Equal(i + 1, cards.Count(k => k.Card.Kind == "LocationConfirmation" && k.Card.StatusLabel == "Đã xác nhận"));
                Assert.Equal(2 - i, cards.Count(k => k.Card.Kind == "LocationConfirmation" && k.Card.StatusLabel == "Chờ bạn"));
            }
            await Layout(); ((ScrollViewer)panel.FindName("TranscriptScroll")).ScrollToTop(); await Layout();
            Assert.Equal(3, Tree(panel).OfType<TextBlock>().Count(t => t.Text == "Đã xác nhận"));
            Capture(panel, "location-cards-confirmed");
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task OldDuplicatedFormsShowOnlyOneCurrentCardAtTheirOriginalPosition() => Sta(async () =>
    {
        var source = Sample(false); var location = source.Cards!.Single(k => k.Kind == "LocationConfirmation");
        var draft = source.Cards!.Single(k => k.Kind == "DraftConfirmation");
        var completed = location with { Id = Guid.NewGuid(), Position = 20, AfterTurnSequence = 3, Status = "Completed", ProposalVersion = 3 };
        var latestDraft = draft with { Id = Guid.NewGuid(), Position = 21, AfterTurnSequence = 3, ProposalVersion = 3 };
        var api = new ChatApi(source with { Cards = source.Cards!.Select(k => k.Kind is "LocationConfirmation" or "DraftConfirmation"
            ? k with { Status = "Invalidated" } : k).Concat([completed, latestDraft]).ToArray() });
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync();
        var visible = vm.Messages.OfType<AiInteractionItem>().ToArray();
        var point = Assert.Single(visible, i => i.Card.Kind == "LocationConfirmation").Card;
        Assert.Equal("Đã xác nhận", point.StatusLabel); Assert.False(point.PickLocation.CanExecute(null));
        Assert.Equal(location.Position, point.Value.Position); Assert.Equal(location.AfterTurnSequence, point.Value.AfterTurnSequence);
        Assert.Single(visible, i => i.Card.Kind == "DraftConfirmation");
        api.Current = api.Current with { Cards = api.Current.Cards!.Select(k => k.Id == latestDraft.Id
            ? k with { ProposalVersion = 4, Fingerprint = "changed", Data = k.Data with { Proposal = k.Data.Proposal! with { Version = 4 } } } : k).ToArray() };
        await vm.ReloadAsync();
        Assert.Contains("Phiên bản 4", Assert.Single(vm.Messages.OfType<AiInteractionItem>(), i => i.Card.Kind == "DraftConfirmation").Card.ProposalSummary);
    });
}

public sealed partial class AiConversationPresentationTests
{
    [Fact]
    public Task ReviewReferenceNavigatesToExistingPlanWithoutDuplicatingCardAndHidesStaleReference() => Sta(async () =>
    {
        var source = Sample(false); var card = source.Cards!.Single(k => k.Kind == "TransportPlan") with { Status = "Completed" };
        var turn = source.Turns[^1] with { Answer = "Đây là phương án đã tính.", DraftAction = null,
            PlanAction = new("Review", card.Data.Plan!.Id, card.Id, "Proposal", 1) };
        var api = new ChatApi(source with { Turns = source.Turns.SkipLast(1).Append(turn).ToArray(),
            Cards = source.Cards!.Select(c => c.Id == card.Id ? card : c).ToArray() });
        using var vm = new AiAssistantViewModel(api); await vm.InitializeAsync(); Guid? selected = null;
        vm.ShowPlanRequested = id => selected = id;
        var reference = Assert.Single(vm.Messages.OfType<AiPlanReferenceItem>());
        reference.Open.Execute(null); Assert.Equal(card.Id, selected);
        Assert.Single(vm.Messages.OfType<AiInteractionItem>(), c => c.Card.Kind == "TransportPlan");
        api.Current = api.Current with { Cards = api.Current.Cards!.Select(c => c.Id == card.Id ? c with { Status = "Invalidated" } : c).ToArray() };
        await vm.ReloadAsync(); Assert.Empty(vm.Messages.OfType<AiPlanReferenceItem>());
    });
    [Fact]
    public Task RouteArrowsRenderWithoutLeakingLatexTokens() => Sta(() =>
    {
        var markdown = new SafeChatMarkdown { Text = @"Kho $\rightarrow$ Lấy 1 $\to$ Giao" };
        var window = Show(markdown);
        try
        {
            var text = string.Concat(Tree(markdown).OfType<TextBlock>().SelectMany(t => t.Inlines.OfType<Run>()).Select(r => r.Text));
            Assert.Contains("Kho → Lấy 1 → Giao", text); Assert.DoesNotContain("\\rightarrow", text);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}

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
