using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class CustomerOrderTemplateStop
{
    public long Id { get; set; }

    public long TemplateId { get; set; }

    public long? SavedAddressId { get; set; }

    public int SequenceNumber { get; set; }

    public StopType StopType { get; set; }

    public string Address { get; set; } = string.Empty;

    public decimal Latitude { get; set; }

    public decimal Longitude { get; set; }

    public DateTimeOffset LocationConfirmedAt { get; set; }

    public string ContactName { get; set; } = string.Empty;

    public string ContactPhone { get; set; } = string.Empty;

    public string HandlingProvider { get; set; } = string.Empty;

    public string? Note { get; set; }

    public CustomerOrderTemplate Template { get; set; } = null!;

    public CustomerSavedAddress? SavedAddress { get; set; }
}
