using Logistics.Application.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
namespace Logistics.UnitTests.Quotations;
public sealed class QuotationPublicationRulesTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private readonly QuotationDraftRules _rules = new(new Clock());
    private static Quotation Quote() => new() { Id = 10, RequestId = 20, VersionNumber = 2, ValidUntil = Now.AddDays(7) };
    private static EmailActionToken Token() => new() { RelatedEntityId = 10, Scope = EmailActionScope.Quotation, ExpiresAt = Now.AddDays(7) };
    [Fact]
    public void Accepted_quotation_of_same_request_blocks_publication()
    {
        var line = new QuotationChargeItem { Id = 1, SequenceNumber = 1, Description = "Phí", Quantity = 1, UnitPrice = 1, ChargeType = QuotationChargeType.Adjustment };
        var same = new Quotation { RequestId = 20, Status = QuotationStatus.Accepted };
        Assert.Contains("RequestId", _rules.ValidatePublication(Quote(), [line], [same]).Keys);
        same.RequestId = 21;
        Assert.Empty(_rules.ValidatePublication(Quote(), [line], [same]));
    }
    [Fact]
    public void Resend_keeps_token_and_does_not_extend_expiry_or_version()
    {
        var quote = Quote(); quote.Status = QuotationStatus.Sent; var token = Token();
        Assert.Empty(_rules.ValidateResend(quote, token, null));
        Assert.Equal(Now.AddDays(7), quote.ValidUntil); Assert.Equal(Now.AddDays(7), token.ExpiresAt);
        Assert.Equal(2, quote.VersionNumber);
    }
    [Theory]
    [InlineData(QuotationStatus.Superseded)]
    [InlineData(QuotationStatus.Accepted)]
    [InlineData(QuotationStatus.Rejected)]
    [InlineData(QuotationStatus.RevisionRequested)]
    public void Terminal_or_superseded_quotation_cannot_be_resent(QuotationStatus status)
    {
        var quote = Quote(); quote.Status = status;
        Assert.Contains("Status", _rules.ValidateResend(quote, Token(), null).Keys);
    }
    [Fact]
    public void Expired_wrong_scope_wrong_version_and_used_token_are_rejected()
    {
        var quote = Quote(); quote.Status = QuotationStatus.Sent;
        var token = Token(); token.ExpiresAt = Now;
        Assert.Contains("ValidUntil", _rules.ValidateResend(quote, token, null).Keys);
        token = Token(); token.RelatedEntityId = 11;
        Assert.Contains("Token", _rules.ValidateResend(quote, token, null).Keys);
        token = Token(); token.Scope = EmailActionScope.Contract;
        Assert.Contains("Token", _rules.ValidateResend(quote, token, null).Keys);
        token = Token(); token.UsedAt = Now;
        Assert.Contains("Status", _rules.ValidateResend(quote, token, null).Keys);
        Assert.Contains("Status", _rules.ValidateResend(quote, Token(), new() { QuotationId = 10, ResponseType = CustomerResponseType.Accepted }).Keys);
    }
}
