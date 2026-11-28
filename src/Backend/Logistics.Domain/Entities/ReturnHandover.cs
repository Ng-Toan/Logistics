using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class ReturnHandover
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public long DriverId { get; set; }
    public ReturnHandoverStatus Status { get; set; } = ReturnHandoverStatus.Pending;
    public DateTimeOffset? HandedOverAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset? ArrivedAt { get; set; }
    public string? CompanyAddress { get; set; }
    public decimal? CompanyLatitude { get; set; }
    public decimal? CompanyLongitude { get; set; }
    public string? LocationSource { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Trip Trip { get; set; } = null!;
    public Driver Driver { get; set; } = null!;
}
