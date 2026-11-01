using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
namespace Logistics.UnitTests.Quotations;
public sealed class QuotationUpdatePlanTests
{
    private static QuotationChargeItem Existing(long id, int sequence, long quote = 10) => new() { Id = id, QuotationId = quote, SequenceNumber = sequence };
    private static QuotationChargeInput Incoming(long? id, int sequence) => new() { Id = id, SequenceNumber = sequence };
    [Fact]
    public void Swap_uses_unique_temporary_positions_disjoint_from_old_and_final_positions()
    {
        var old = new[] { Existing(100, 1), Existing(200, int.MaxValue) };
        var input = new[] { Incoming(200, 1), Incoming(100, 2) };
        var plan = QuotationDraftUpdatePlan.Build(10, old, input);
        Assert.Empty(plan.RemovedIds);
        Assert.Equal(new long[] { 100, 200 }, plan.TemporarySequences.Keys.Order());
        Assert.Equal(2, plan.TemporarySequences.Values.Distinct().Count());
        Assert.All(plan.TemporarySequences.Values, i => { Assert.True(i > 0); Assert.DoesNotContain(i, new[] { 1, 2, int.MaxValue }); });
        Assert.Equal(1, old[0].SequenceNumber); Assert.Equal(int.MaxValue, old[1].SequenceNumber);
    }
    [Fact]
    public void Delete_and_add_do_not_recreate_retained_rows()
    {
        var plan = QuotationDraftUpdatePlan.Build(10, [Existing(100, 1), Existing(200, 2)], [Incoming(200, 1), Incoming(null, 2)]);
        Assert.Equal(100L, Assert.Single(plan.RemovedIds)); Assert.Equal(200L, Assert.Single(plan.TemporarySequences).Key);
    }
    [Fact]
    public void Missing_or_foreign_line_is_rejected_at_the_requested_row()
    {
        var error = Assert.Throws<ValidationException>(() => QuotationDraftUpdatePlan.Build(10,
            [Existing(100, 1), Existing(200, 2, 99)], [Incoming(100, 1), Incoming(200, 2)]));
        Assert.Contains("Items[1].Id", error.Errors.Keys);
        Assert.Throws<ValidationException>(() => QuotationDraftUpdatePlan.Build(10, [], [Incoming(999, 1)]));
    }
    [Fact]
    public void Empty_draft_removes_all_children_without_allocating_positions()
    {
        var plan = QuotationDraftUpdatePlan.Build(10, [Existing(100, 1)], []);
        Assert.Equal(100L, Assert.Single(plan.RemovedIds)); Assert.Empty(plan.TemporarySequences);
    }
    [Fact]
    public void Version_and_row_version_remain_independent_and_stale_writes_are_rejected()
    {
        var quote = new Quotation { RequestId = 20, VersionNumber = 3, RowVersion = 8 };
        var input = new UpdateQuotationDraftRequest { RequestId = 20, RowVersion = 8 };
        QuotationDraftUpdatePlan.CheckHeader(quote, input);
        Assert.Equal(3, quote.VersionNumber); Assert.Equal(8L, quote.RowVersion);
        Assert.Throws<ConflictException>(() => QuotationDraftUpdatePlan.CheckHeader(quote, new() { RequestId = 20, RowVersion = 7 }));
        foreach (var status in Enum.GetValues<QuotationStatus>().Where(s => s != QuotationStatus.Draft))
        { quote.Status = status; Assert.Throws<ConflictException>(() => QuotationDraftUpdatePlan.CheckHeader(quote, input)); }
    }
}
