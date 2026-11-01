using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;

namespace Logistics.Application.Quotations;

public static class QuotationStoredMoney
{
    public const short EmailPayloadVersion = 2; // v1 included obsolete VAT/decimal policy.

    // Old sent records remain readable and unchanged, but cannot be newly accepted
    // or resent under a misleading final-price/whole-VND interpretation.
    public static bool IsValid(Quotation quote, IReadOnlyList<QuotationChargeItem> lines)
    {
        if (lines.Count == 0 || !QuotationMoney.IsWholeVnd(quote.TotalAmount) || quote.TotalAmount <= 0
            || quote.DiscountAmount != 0 || quote.SubtotalAmount != quote.TotalAmount) return false;
        decimal total = 0;
        try
        {
            foreach (var line in lines)
            {
                if (line.Quantity <= 0 || line.Quantity > 99999999999.999m || decimal.Round(line.Quantity, 3) != line.Quantity
                    || !QuotationMoney.IsWholeVnd(line.UnitPrice) || !QuotationMoney.IsWholeVnd(line.Amount)
                    || line.Amount != QuotationMoney.LineAmount(line.Quantity, line.UnitPrice)) return false;
                total = checked(total + line.Amount);
            }
        }
        catch (OverflowException) { return false; }
        return total == quote.TotalAmount;
    }
}
