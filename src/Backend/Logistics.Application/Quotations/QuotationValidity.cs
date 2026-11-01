namespace Logistics.Application.Quotations;
public static class QuotationValidity
{
    public static DateTimeOffset AtCreation(DateTimeOffset serverCreatedAt, DateTimeOffset? explicitlySelected)
        => explicitlySelected ?? serverCreatedAt.Add(TimeSpan.FromHours(7 * 24));
}
