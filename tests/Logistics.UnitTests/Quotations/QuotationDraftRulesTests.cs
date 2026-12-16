using Logistics.Application.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.UnitTests.Quotations;

public class QuotationDraftRulesTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly QuotationDraftRules _rules = new(new Clock(Now));

    [Fact]
    public void Only_normal_approved_original_requests_are_eligible()
    {
        foreach (var status in Enum.GetValues<TransportRequestStatus>())
        {
            var errors = _rules.ValidateRequest(new() { Status = status });
            Assert.Equal(status == TransportRequestStatus.Approved, errors.Count == 0);
        }
        Assert.NotEmpty(_rules.ValidateRequest(null));
        Assert.NotEmpty(_rules.ValidateRequest(new() { Status = TransportRequestStatus.Approved, RequestType = TransportRequestType.Redelivery }));
        Assert.NotEmpty(_rules.ValidateRequest(new() { Status = TransportRequestStatus.Approved, ParentRequestId = 3 }));
        Assert.NotEmpty(_rules.ValidateRequest(new() { Status = TransportRequestStatus.Approved, DeletedAt = Now }));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void Expiry_is_checked_against_a_controlled_server_clock(int seconds, bool valid)
    {
        var quote = new Quotation { RequestId = 1, ValidUntil = Now.AddSeconds(seconds) };
        Assert.Equal(valid, !_rules.ValidateSend(quote, [Line()]).ContainsKey("ValidUntil"));
    }

    private static QuotationChargeItem Line() => new()
    {
        Id = 1, SequenceNumber = 1, Description = "Phí", ChargeType = QuotationChargeType.Weight,
        Quantity = 2, UnitPrice = 10, Amount = 999 // Stored/client aggregate must not determine validation.
    };

    [Fact]
    public void Send_uses_recalculated_lines_and_requires_positive_total()
    {
        var quote = new Quotation { RequestId = 1, ValidUntil = Now.AddDays(1), TotalAmount = -1 };
        Assert.Empty(_rules.ValidateSend(quote, [Line()]));
        Assert.Contains("Items", _rules.ValidateSend(quote, []).Keys);
        var zero = Line(); zero.UnitPrice = 0;
        Assert.Contains("Items", _rules.ValidateSend(quote, [zero]).Keys);
    }

    [Fact]
    public void Sent_quotation_cannot_pass_draft_send_guard()
        => Assert.Contains("Status", _rules.ValidateSend(new() { RequestId = 1,
            Status = QuotationStatus.Sent, ValidUntil = Now.AddDays(1) }, [Line()]).Keys);
}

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
