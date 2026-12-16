using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Quotations;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Logistics.UnitTests.Quotations;

public sealed class QuotationReplyContractTests
{
    [Theory]
    [InlineData("ACCEPTED", null, true)]
    [InlineData("ACCEPTED", " \t\n", true)]
    [InlineData("REJECTED", null, false)]
    [InlineData("REJECTED", "   ", false)]
    [InlineData("REVISION_REQUESTED", "", false)]
    [InlineData("REVISION_REQUESTED", "  Cần sửa giá  ", true)]
    [InlineData("REJECTED", "Không đồng ý", true)]
    [InlineData("ACCEPTED", "123456", false)]
    [InlineData("REJECTED", "123456", false)]
    [InlineData("REVISION_REQUESTED", "123456", false)]
    [InlineData("REJECTED", "١٢٣٤٥٦", false)]
    [InlineData("REJECTED", "--- !!!", false)]
    [InlineData("REVISION_REQUESTED", "😀😀", false)]
    [InlineData("REJECTED", "Sai giá 10%", true)]
    [InlineData("ACCEPTED", "Đồng ý giá 1000", false)]
    [InlineData("ACCEPTED", "Cần\nsửa giá", false)]
    [InlineData("REVISION_REQUESTED", "Cần sửa\nphí bốc xếp", true)]
    [InlineData("REVISION_REQUESTED", "\U00010400", true)]
    [InlineData("INVALID", "Reason", false)]
    public void Decision_and_reason_follow_agreed_rules(string decision, string? comment, bool expected)
    {
        var input = new QuotationReplyRequest { Decision = decision, Comment = comment };
        Assert.Equal(expected, Validator.TryValidateObject(input, new(input), [], true));
        Assert.Equal(string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(), input.Comment);
    }
    [Fact]
    public void Long_multiline_reason_remains_valid_without_an_unrequested_length_limit()
    {
        var comment="Lý do\n"+new string('Á',5000);
        var input=new QuotationReplyRequest{Decision="REVISION_REQUESTED",Comment=comment};
        Assert.True(Validator.TryValidateObject(input,new(input),[],true));Assert.Equal(comment,input.Comment);
    }
    [Fact]
    public void Client_cannot_supply_responded_email_or_server_state_in_reply_body()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<QuotationReplyRequest>(
            "{\"decision\":\"ACCEPTED\",\"respondedEmail\":\"attacker@example.invalid\"}", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<QuotationReplyRequest>(
            "{\"decision\":\"ACCEPTED\",\"quotationId\":99}", options));
    }
}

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

public sealed class QuotationReplyTokenTests
{
    [Fact]
    public void Generated_capability_is_random_scoped_and_roundtrips_without_changing_log20_hash()
    {
        var first = QuotationReplyToken.Create(); var second = QuotationReplyToken.Create();
        Assert.Matches(@"\A[A-Za-z0-9_-]{43}\z", first.Token);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(first.Hash, QuotationReplyToken.Hash(first.Token));
        Assert.Equal(64, first.Hash.Length);
        Assert.NotEqual(new CustomerVerificationTokenGenerator().ComputeHash(first.Token), first.Hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    public void Invalid_token_is_rejected_before_database_lookup(string? token)
        => Assert.Null(QuotationReplyToken.Hash(token));
}
