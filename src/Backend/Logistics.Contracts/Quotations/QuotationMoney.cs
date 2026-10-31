namespace Logistics.Contracts.Quotations;
public static class QuotationMoney
{
    // Storage remains numeric(18,2); the business limit is its greatest whole VND.
    public const decimal MaximumVnd = 9999999999999999m;
    public static bool IsWholeVnd(decimal value) => value >= 0 && value <= MaximumVnd && decimal.Truncate(value) == value;
    public static decimal LineAmount(decimal quantity, decimal unitPrice)
        => decimal.Round(checked(quantity * unitPrice), 0, MidpointRounding.AwayFromZero);
}
