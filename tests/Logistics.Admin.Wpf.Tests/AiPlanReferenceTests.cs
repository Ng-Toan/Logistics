using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Controls;
using Logistics.Contracts.AiAssistant;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Logistics.Admin.Wpf.Tests;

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
