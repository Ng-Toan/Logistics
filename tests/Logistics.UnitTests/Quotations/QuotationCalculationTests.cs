using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;

namespace Logistics.UnitTests.Quotations;

public class QuotationCalculationTests
{
    private static CreateQuotationDraftRequest Input(params (decimal Quantity, decimal Price)[] values) => new()
    {
        RequestId = 1, ValidUntil = DateTimeOffset.MaxValue,
        Items = values.Select((v, i) => new QuotationChargeInput
        {
            ClientKey = Guid.NewGuid(), SequenceNumber = i + 1, ChargeType = "ADJUSTMENT",
            Description = "Phí thủ công", Quantity = v.Quantity, UnitPrice = v.Price
        }).ToList()
    };

    [Fact] public void Fractional_quantity_and_integer_price_round_each_line_then_sum()
    {
        var result = QuotationAmountCalculator.Calculate(Input((.125m, 100m), (.5m, 1m)));
        Assert.Empty(result.Errors); Assert.Equal(14m,result.Total);
        Assert.Equal(new[] { 13m,1m },result.Lines.Select(l=>l.Amount));
        Assert.Equal(13m,QuotationMoney.LineAmount(.125m,100m));
        Assert.Equal(100013m,QuotationMoney.LineAmount(1,100000)+QuotationMoney.LineAmount(.125m,100m));
        Assert.Equal(2m,QuotationMoney.LineAmount(.005m,100)+QuotationMoney.LineAmount(.005m,100));
        Assert.Throws<OverflowException>(()=>QuotationMoney.LineAmount(decimal.MaxValue,2));
    }
    [Fact] public void Two_midpoints_are_rounded_independently_not_after_sum()
    {
        var result=QuotationAmountCalculator.Calculate(Input((.5m,1m),(.5m,1m)));
        Assert.Empty(result.Errors); Assert.Equal(2m,result.Total);
    }
    [Theory] [InlineData("100.01")] [InlineData("0.1")] [InlineData("-1")]
    public void Fractional_or_negative_unit_price_is_rejected(string raw)
    {
        var result=QuotationAmountCalculator.Calculate(Input((1m,decimal.Parse(raw,System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Contains("Items[0].UnitPrice",result.Errors.Keys);Assert.Null(result.Total);
    }
    [Fact] public void Product_and_total_overflow_are_validation_errors()
    {
        Assert.Contains("Items[0].UnitPrice",QuotationAmountCalculator.Calculate(Input((99999999999.999m,QuotationMoney.MaximumVnd))).Errors.Keys);
        Assert.Equal(QuotationMoney.MaximumVnd,QuotationAmountCalculator.Calculate(Input((1m,QuotationMoney.MaximumVnd))).Total);
        var result=QuotationAmountCalculator.Calculate(Input((1m,QuotationMoney.MaximumVnd),(1m,1m)));
        Assert.Contains("Items",result.Errors.Keys);Assert.Null(result.Total);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(12L)]
    public void Calculation_does_not_require_or_apply_an_automatic_pricing_rule(long? pricingRuleId)
    {
        var input = new CreateQuotationDraftRequest
        {
            RequestId = 1, PricingRuleId = pricingRuleId, ValidUntil = DateTimeOffset.MaxValue,
            Items = Input((2m, 12m)).Items
        };
        Assert.Equal(24m, QuotationAmountCalculator.Calculate(input).Total);
    }
}

public sealed class QuotationStoredMoneyTests
{
    [Fact] public void New_whole_vnd_snapshot_is_valid_but_legacy_fractional_values_are_not_rewritten()
    {
        var q = new Quotation { SubtotalAmount = 13, TotalAmount = 13 };
        var line = new QuotationChargeItem { Quantity = .125m, UnitPrice = 100, Amount = 13 };
        Assert.True(QuotationStoredMoney.IsValid(q, [line]));
        q.SubtotalAmount = q.TotalAmount = 12.50m; line.UnitPrice = 100.01m; line.Amount = 12.50m;
        Assert.False(QuotationStoredMoney.IsValid(q, [line]));
        Assert.Equal(12.50m, q.TotalAmount); Assert.Equal(100.01m, line.UnitPrice); Assert.Equal(12.50m, line.Amount);
    }
    [Fact] public void Integral_values_still_require_server_formula_and_exact_sum()
    {
        var q = new Quotation { SubtotalAmount = 14, TotalAmount = 14 };
        var line = new QuotationChargeItem { Quantity = .125m, UnitPrice = 100, Amount = 14 };
        Assert.False(QuotationStoredMoney.IsValid(q, [line]));
        line.Amount = 13; Assert.False(QuotationStoredMoney.IsValid(q, [line]));
    }
}
