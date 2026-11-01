using Logistics.Contracts.Quotations;

namespace Logistics.Application.Quotations;

public sealed record QuotationCalculatedLine(Guid ClientKey, int SequenceNumber, decimal Amount);
public sealed record QuotationCalculation(IReadOnlyList<QuotationCalculatedLine> Lines, decimal? Total,
    IReadOnlyDictionary<string, string[]> Errors);

public static class QuotationAmountCalculator
{
    private const decimal MaximumMoney = QuotationMoney.MaximumVnd;

    // Source decision: whole VND, round each line AwayFromZero, then sum.
    public static QuotationCalculation Calculate(QuotationDraftInput input)
    {
        var errors = QuotationDraftValidator.Validate(input).ToDictionary(p => p.Key, p => p.Value);
        if (errors.Count != 0) return new([], null, errors);
        List<QuotationCalculatedLine> lines = [];
        decimal total = 0;
        for (var i = 0; i < input.Items.Count; i++)
        {
            var line = input.Items[i];
            decimal amount;
            try { amount = QuotationMoney.LineAmount(line.Quantity!.Value, line.UnitPrice!.Value); }
            catch (OverflowException)
            {
                errors[$"Items[{i}].UnitPrice"] = ["Thành tiền của dòng vượt giới hạn numeric(18,2)."];
                continue;
            }
            if (amount > MaximumMoney)
                errors[$"Items[{i}].UnitPrice"] = ["Thành tiền của dòng vượt giới hạn numeric(18,2)."];
            else
            {
                lines.Add(new(line.ClientKey, line.SequenceNumber, amount));
                total += amount;
                if (total > MaximumMoney) errors["Items"] = ["Tổng báo giá vượt giới hạn numeric(18,2)."];
            }
        }
        return errors.Count == 0 ? new(lines, total, errors) : new([], null, errors);
    }
}
