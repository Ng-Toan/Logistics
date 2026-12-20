using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class CustomerSavedAddress
{
    public long Id { get; set; }

    public long CustomerId { get; set; }

    public string Label { get; set; } = string.Empty;

    public StopType? DefaultStopType { get; set; }

    public string Address { get; set; } = string.Empty;

    public decimal Latitude { get; set; }

    public decimal Longitude { get; set; }

    public DateTimeOffset LocationConfirmedAt { get; set; }

    public string ContactName { get; set; } = string.Empty;

    public string ContactPhone { get; set; } = string.Empty;

    public string DefaultHandlingProvider { get; set; } = string.Empty;

    public string? Note { get; set; }

    public bool IsActive { get; set; } = true;

    public long? CreatedByAccountId { get; set; }

    public long RowVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Customer Customer { get; set; } = null!;
}
