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
