using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.AiAssistant;
using Logistics.Admin.Wpf.Views.AiAssistant;
using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Tests;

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
