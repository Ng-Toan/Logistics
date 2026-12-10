using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.AiAssistant;

public partial class AiAssistantPanel : UserControl
{
    public AiAssistantViewModel Model { get; }
    public event Action? CloseRequested;
    private readonly IRequestStopLocationPicker? picker;
    private readonly ITransportRequestApiClient? requests;
    private bool followingTail = true, attached, composing;
    private double readingOffset;
    public AiAssistantPanel(AiAssistantViewModel model, IRequestStopLocationPicker? picker = null, ITransportRequestApiClient? requests = null)
    {
        InitializeComponent(); Model = model; this.picker = picker; this.requests = requests; DataContext = model;
        Model.FocusComposerRequested = () => Composer.Focus();
        Model.ShowPlanRequested = id =>
        {
            var item = Model.Messages.OfType<AiInteractionItem>().SingleOrDefault(item => item.Card.Value.Id == id);
            if (item is not null && ConversationItems.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement target)
            { followingTail = false; target.BringIntoView(); }
        };
        Model.EditProposalRequested = EditProposalAsync;
        Model.PickLocationRequested = PickLocationAsync;
        Model.OpenRequestRequested = id => new TransportRequestDetailWindow(id) { Owner = Window.GetWindow(this) }.Show();
        Composer.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler((_, _) => composing = true), true);
        Composer.AddHandler(TextCompositionManager.PreviewTextInputUpdateEvent, new TextCompositionEventHandler((_, _) => composing = true), true);
        Composer.AddHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler((_, _) => composing = false), true);
        Composer.LostKeyboardFocus += (_, _) => composing = false;
    }
    private void Panel_Loaded(object sender, RoutedEventArgs e)
    {
        if (attached) return; attached = true;
        lastConversation = Model.ConversationId;
        Model.Messages.CollectionChanged += MessagesChanged;
        Model.PropertyChanged += ModelPropertyChanged;
        ScheduleScroll();
    }
    private void Panel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!attached) return; attached = false;
        Model.Messages.CollectionChanged -= MessagesChanged;
        Model.PropertyChanged -= ModelPropertyChanged;
    }
    private void ModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Model.ConversationId))
        {
            // Only an actual context/conversation switch resets the reading position.
            var id = Model.ConversationId;
            if (id != lastConversation) { lastConversation = id; followingTail = true; NewMessagesButton.Visibility = Visibility.Collapsed; ScheduleScroll(); }
        }
    }
    private Guid? lastConversation;
    private void MessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!followingTail && e.NewItems?.OfType<AiConversationItem>().Any(i => i is not AiProgressItem) == true)
            NewMessagesButton.Visibility = Visibility.Visible;
        ScheduleScroll();
    }
    private void ScheduleScroll()
    {
        var follow = followingTail; var offset = readingOffset;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsLoaded) return;
            if (follow) TranscriptScroll.ScrollToEnd();
            else TranscriptScroll.ScrollToVerticalOffset(Math.Min(offset, TranscriptScroll.ScrollableHeight));
        }));
    }
    private void Transcript_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Extent changes come from new content, not a decision by the reader to follow the tail.
        if (Math.Abs(e.ExtentHeightChange) < 0.01 && Math.Abs(e.VerticalChange) > 0.01)
        {
            followingTail = TranscriptScroll.ScrollableHeight - TranscriptScroll.VerticalOffset <= 24;
            readingOffset = TranscriptScroll.VerticalOffset;
            if (followingTail) NewMessagesButton.Visibility = Visibility.Collapsed;
        }
    }
    private void Newest_Click(object sender, RoutedEventArgs e)
    { followingTail = true; NewMessagesButton.Visibility = Visibility.Collapsed; TranscriptScroll.ScrollToEnd(); }
    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private async void New_Click(object sender, RoutedEventArgs e) => await Model.NewAsync();
    private async void MoreHistory_Click(object sender, RoutedEventArgs e) => await Model.MoreHistoryAsync();
    private void Suggestion_Click(object sender, RoutedEventArgs e)
    { if (sender is Button { DataContext: string suggestion }) Model.UseSuggestion(suggestion); }
    private async void Send_Click(object sender, RoutedEventArgs e) => await Model.SendAsync();
    internal static bool ShouldSend(Key key, ModifierKeys modifiers, bool isComposing) =>
        key == Key.Enter && !modifiers.HasFlag(ModifierKeys.Shift) && !isComposing;
    private async void Composer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!ShouldSend(e.Key, Keyboard.Modifiers, composing)) return;
        e.Handled = true;
        if (Model.CanSend) await Model.SendAsync();
    }
    private Task EditProposalAsync(AiCardResponse card)
    {
        if (!Model.IsCurrentCard(card) || card.Data.Proposal is not { } proposal) return Task.CompletedTask;
        var dialog = new TransportRequestEditorWindow(proposal.Payload) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true && dialog.EditedProposal is { } payload)
            return Model.SaveProposalAsync(payload, proposal.Id, proposal.Version);
        return Task.CompletedTask;
    }
    private async Task PickLocationAsync(AiCardResponse card)
    {
        try
        {
            if (!Model.IsCurrentCard(card) || card.ProposalVersion is not { } version || card.Fingerprint is not { } fingerprint || card.Data.StopKey is not { } key) return;
            var stop = card.Data.Stop ?? card.Data.Proposal?.Payload.Stops.SingleOrDefault(s => s.ClientKey == key);
            if (stop is null) return;
            var map = picker ?? App.Services.GetRequiredService<IRequestStopLocationPicker>();
            var client = requests ?? App.Services.GetRequiredService<ITransportRequestApiClient>();
            var context = $"{card.Id:N}:{version}:{fingerprint}";
            var request = new RequestStopLocationRequest([new(key, null, stop.StopType, stop.SequenceNumber, stop.Address,
                stop.Latitude?.ToString(CultureInfo.InvariantCulture) ?? "", stop.Longitude?.ToString(CultureInfo.InvariantCulture) ?? "")],
                [], context, key);
            await map.PickAsync(request, Window.GetWindow(this), async (selection, ct) =>
            {
                if (!Model.IsCurrentCard(card) || selection.ContextVersion != context || selection.Stops.Count != 1 ||
                    selection.Stops[0] is not { AdminConfirmed: true } chosen || chosen.ClientKey != key ||
                    !TransportRequestStopEditorItem.IsValidLocation(chosen))
                    return new(LocationSelectionStatus.Stale);
                var receipt = await client.ConfirmLocationAsync(new() { ClientKey = key, Address = chosen.Address,
                    Latitude = chosen.Latitude, Longitude = chosen.Longitude }, ct);
                if (!Model.IsCurrentCard(card)) return new(LocationSelectionStatus.Stale);
                if (!await Model.ApplyLocationAsync(card.Id, new(key, chosen.Address, chosen.Latitude, chosen.Longitude, receipt.Token)))
                    throw new AuthenticationApiException("Chưa áp dụng được vị trí. Đọc lại hội thoại trước khi tiếp tục.");
                return new(LocationSelectionStatus.Applied, receipt.IsInServiceArea);
            }, Model.SessionCancellation);
        }
        catch (Exception error) { if (Model.IsCurrentCard(card)) Model.ReportClientError(error, card.Id); }
    }
}
