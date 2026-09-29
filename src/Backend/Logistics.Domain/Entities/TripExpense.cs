using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class TripExpense
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public TripExpenseType ExpenseType { get; set; }
    public decimal Amount { get; set; }
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset IncurredAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long RowVersion { get; set; }

    public Trip Trip { get; set; } = null!;
}
