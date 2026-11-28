using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class GpsLocation
{
    public long Id { get; set; }
    public Guid? SampleId { get; set; }
    public long TripId { get; set; }
    public long DriverId { get; set; }
    public decimal Latitude { get; set; }
    public decimal Longitude { get; set; }
    public decimal? AccuracyMeters { get; set; }
    public decimal? SpeedKph { get; set; }
    public decimal? HeadingDegrees { get; set; }
    public GpsSource Source { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }

    public Trip Trip { get; set; } = null!;
    public Driver Driver { get; set; } = null!;
}
