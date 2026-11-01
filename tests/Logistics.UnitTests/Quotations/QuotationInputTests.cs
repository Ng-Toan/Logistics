using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;

namespace Logistics.UnitTests.Quotations;

public class QuotationInputTests
{
    [Theory]
    [InlineData("0901234567", true)]
    [InlineData(" 0901234567 ", true)]
    [InlineData("0901234567\n", true)]
    [InlineData("090123456", false)]
    [InlineData("09012345678", false)]
    [InlineData("090123456789", false)]
    [InlineData("1901234567", false)]
    [InlineData("09012a4567", false)]
    [InlineData("090 1234567", false)]
    [InlineData("0901234567\n1", false)]
    [InlineData("０９０１２３４５６７", false)]
    public void Phone_preserves_strict_ascii_rule(string input, bool valid)
        => Assert.Equal(valid, QuotationValidation.PhoneError(input, true) is null);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_phone_depends_on_required_flag(string? input)
    {
        Assert.Null(QuotationValidation.PhoneError(input, false));
        Assert.Equal(QuotationValidation.PhoneMessage, QuotationValidation.PhoneError(input, true));
    }

    private static CreateQuotationDraftRequest Draft(params QuotationChargeInput[] items) => new()
    {
        RequestId = 1, ValidUntil = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Items = items.ToList()
    };

    private static QuotationChargeInput Line(decimal quantity = 1, decimal price = 0,
        string description = "Phí vận chuyển", int sequence = 1, Guid? key = null) => new()
    {
        ClientKey = key ?? Guid.NewGuid(), ChargeType = "WEIGHT", Description = description,
        Quantity = quantity, UnitPrice = price, SequenceNumber = sequence
    };

    [Fact]
    public void Manual_contract_does_not_require_pricing_rule_and_allows_empty_draft()
        => Assert.Empty(QuotationDraftValidator.Validate(Draft()));

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("0.0001")]
    [InlineData("100000000000")]
    public void Quantity_rejects_nonpositive_and_schema_overflow(string quantity)
    {
        var result = QuotationDraftValidator.Validate(Draft(Line(decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Contains("Items[0].Quantity", result.Keys);
    }

    [Theory]
    [InlineData("-0.01")]
    [InlineData("1.001")]
    [InlineData("10000000000000000")]
    public void Price_rejects_negative_precision_and_overflow(string price)
    {
        var result = QuotationDraftValidator.Validate(Draft(Line(price: decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Contains("Items[0].UnitPrice", result.Keys);
    }

    [Fact]
    public void Maximum_schema_values_and_trimmed_description_are_preserved()
    {
        var line = Line(99999999999.999m, 9999999999999999m, "  Phí  ");
        Assert.Equal("Phí", line.Description);
        // Valid fields do not imply their product is valid; monetary calculation is a separate gate.
        Assert.Empty(QuotationDraftValidator.Validate(Draft(line)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(251)]
    public void Description_rejects_blank_and_overlength(int length)
        => Assert.Contains("Items[0].Description", QuotationDraftValidator.Validate(Draft(Line(description: length == 0 ? "  " : new string('x', length)))).Keys);

    [Fact]
    public void Duplicate_line_identity_is_rejected_independently_of_sequence()
    {
        var key = Guid.NewGuid();
        Assert.Contains("Items", QuotationDraftValidator.Validate(Draft(Line(key: key), Line(sequence: 2, key: key))).Keys);
    }

    [Fact]
    public void Discount_is_not_supported_this_release()
    {
        var input = new CreateQuotationDraftRequest { RequestId = 1, ValidUntil = DateTimeOffset.MaxValue, DiscountAmount = 1 };
        Assert.Contains("DiscountAmount", QuotationDraftValidator.Validate(input).Keys);
    }

    [Fact]
    public void Discount_charge_cannot_bypass_the_no_discount_policy()
    {
        var line = new QuotationChargeInput { ClientKey = Guid.NewGuid(), SequenceNumber = 1,
            ChargeType = "DISCOUNT", Description = "Chiết khấu", Quantity = 1, UnitPrice = 0 };
        Assert.Contains("Items[0].ChargeType", QuotationDraftValidator.Validate(Draft(line)).Keys);
    }
}
