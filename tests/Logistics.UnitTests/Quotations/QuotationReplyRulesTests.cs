using Logistics.Application.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.UnitTests.Quotations;

public sealed class QuotationReplyRulesTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static Quotation Quote() => new() { Id = 7, Status = QuotationStatus.Sent, ValidUntil = Now.AddDays(1) };
    private static EmailActionToken Token() => new() { Scope = EmailActionScope.Quotation, RelatedEntityId = 7, ExpiresAt = Now.AddDays(1) };

    [Theory]
    [InlineData(CustomerResponseType.Accepted)]
    [InlineData(CustomerResponseType.Rejected)]
    [InlineData(CustomerResponseType.RevisionRequested)]
    public void Valid_anonymous_token_can_decide_without_account(CustomerResponseType decision)
    {
        Assert.Equal(QuotationReplyPermission.Record, QuotationReplyRules.Evaluate(Quote(), Token(), null, decision, false, false, Now));
    }

    [Fact]
    public void Recorded_decision_is_replayed_after_expiry_but_cannot_be_changed()
    {
        var quote = Quote(); quote.ValidUntil = Now;
        var token = Token(); token.ExpiresAt = Now; token.UsedAt = Now;
        var previous = new QuotationResponse { QuotationId = 7, ResponseType = CustomerResponseType.Accepted };
        Assert.Equal(QuotationReplyPermission.Replay, QuotationReplyRules.Evaluate(quote, token, previous, CustomerResponseType.Accepted, true, true, Now));
        Assert.Equal(QuotationReplyPermission.Conflict, QuotationReplyRules.Evaluate(quote, token, previous, CustomerResponseType.Rejected, false, false, Now));
        token.Scope = EmailActionScope.Contract;
        Assert.Equal(QuotationReplyPermission.Unavailable, QuotationReplyRules.Evaluate(quote, token, previous, CustomerResponseType.Accepted, false, false, Now));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void New_publication_or_other_acceptance_blocks_new_decision(bool newer, bool accepted)
    {
        Assert.Equal(QuotationReplyPermission.Unavailable, QuotationReplyRules.Evaluate(Quote(), Token(), null, CustomerResponseType.Accepted, newer, accepted, Now));
    }

    [Fact]
    public void Boundary_expiry_wrong_identity_used_and_draft_are_blocked()
    {
        var quote = Quote(); var token = Token();
        token.ExpiresAt = Now;
        AssertBlocked(); token = Token(); token.RelatedEntityId = 8;
        AssertBlocked(); token = Token(); token.SelectedAction = CustomerResponseType.Accepted;
        AssertBlocked(); token = Token(); quote.Status = QuotationStatus.Draft;
        AssertBlocked(); quote = Quote(); quote.ValidUntil = Now;
        AssertBlocked();
        void AssertBlocked() => Assert.Equal(QuotationReplyPermission.Unavailable,
            QuotationReplyRules.Evaluate(quote, token, null, CustomerResponseType.Accepted, false, false, Now));
    }
}
