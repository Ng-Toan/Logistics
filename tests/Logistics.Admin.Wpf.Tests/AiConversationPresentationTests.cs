using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;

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
    private static void Capture(FrameworkElement panel, string name)
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG36_UI_OUTPUT") is not { Length: > 0 } output) return;
        Directory.CreateDirectory(output);
        var image = new RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(panel); var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(output, name + ".png")); png.Save(file);
    }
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
