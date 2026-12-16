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
    [InlineData("0901234567\nX", false)]
    [InlineData("０９０１２３４５６７", false)]
    [InlineData("0٩٠١٢٣٤٥٦٧", false)]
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

    [Fact]
    public void Quantity_and_price_reject_null_and_decimal_max_and_accept_min_positive()
    {
        foreach (var q in new decimal?[] { null, decimal.MaxValue })
            Assert.Contains("Items[0].Quantity", QuotationDraftValidator.Validate(Draft(new QuotationChargeInput
            { ClientKey = Guid.NewGuid(), ChargeType = "ADJUSTMENT", Description = "Phí", Quantity = q, UnitPrice = 100, SequenceNumber = 1 })).Keys);
        foreach (var q in new[] { .001m, .125m })
            Assert.Empty(QuotationDraftValidator.Validate(Draft(Line(q, 0))));
        foreach (var p in new decimal?[] { null, decimal.MaxValue })
            Assert.Contains("Items[0].UnitPrice", QuotationDraftValidator.Validate(Draft(new QuotationChargeInput
            { ClientKey = Guid.NewGuid(), ChargeType = "ADJUSTMENT", Description = "Phí", Quantity = 1, UnitPrice = p, SequenceNumber = 1 })).Keys);
        Assert.Contains("Items", QuotationDraftValidator.Validate(new CreateQuotationDraftRequest { RequestId = 1, Items = [null!] }).Keys);
        Assert.Contains("RequestId", QuotationDraftValidator.Validate(new CreateQuotationDraftRequest { RequestId = 0 }).Keys);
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
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" \t\r\n", false)]
    [InlineData("123", false)]
    [InlineData("١٢٣", false)]
    [InlineData("---", false)]
    [InlineData(" Phí có dấu ", true)]
    [InlineData("Phí bốc xếp đợt 2", true)]
    [InlineData("3M", true)]
    [InlineData("Phí\nvận chuyển", true)]
    public void Description_requires_letters_and_trims(string? value, bool valid)
        => Assert.Equal(valid, !QuotationDraftValidator.Validate(Draft(Line(description: value!))).ContainsKey("Items[0].Description"));

    [Theory]
    [InlineData(250, true)]
    [InlineData(251, false)]
    public void Description_respects_exact_length_boundary(int length, bool valid)
        => Assert.Equal(valid, !QuotationDraftValidator.Validate(Draft(Line(description: new string('Á', length)))).ContainsKey("Items[0].Description"));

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

public sealed class QuotationNumberTests
{
    [Theory]
    [InlineData(1L, "QUO-000001")]
    [InlineData(999999L, "QUO-999999")]
    [InlineData(1000000L, "QUO-1000000")]
    public void Formats_reserved_server_identity_without_truncation(long id, string expected)
        => Assert.Equal(expected, QuotationNumber.Format(id));
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void Invalid_identity_is_rejected(long id)
        => Assert.Throws<ArgumentOutOfRangeException>(() => QuotationNumber.Format(id));
}

public sealed class QuotationValidityTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(-5)]
    public void Default_is_exactly_168_hours_from_server_creation(int offset)
    {
        var created = new DateTimeOffset(2030, 12, 28, 23, 59, 38, TimeSpan.FromHours(offset));
        var expiry = QuotationValidity.AtCreation(created, null);
        Assert.Equal(TimeSpan.FromHours(168), expiry - created);
        Assert.Equal(created.AddHours(168), expiry);
    }
    [Fact]
    public void Admin_selected_expiry_is_preserved_exactly()
    {
        var created = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var selected = created.AddHours(11).AddSeconds(9);
        Assert.Equal(selected, QuotationValidity.AtCreation(created, selected));
    }
    [Fact]
    public void Only_creation_accepts_missing_expiry_as_server_default()
    {
        Assert.Empty(QuotationDraftValidator.Validate(new CreateQuotationDraftRequest { RequestId = 1 }));
        Assert.Contains("ValidUntil", QuotationDraftValidator.Validate(new UpdateQuotationDraftRequest { RequestId = 1, RowVersion = 0 }).Keys);
    }
}
