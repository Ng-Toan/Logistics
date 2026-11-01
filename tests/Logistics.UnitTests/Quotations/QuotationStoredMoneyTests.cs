using Logistics.Application.Quotations;
using Logistics.Domain.Entities;

namespace Logistics.UnitTests.Quotations;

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
