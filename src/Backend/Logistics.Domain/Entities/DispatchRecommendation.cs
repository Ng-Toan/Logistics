using System.Text.Json;

namespace Logistics.Domain.Entities;

public class DispatchRecommendation
{
    public long Id { get; set; }
    public long TripId { get; set; }
    public long DriverId { get; set; }
    public int RankNumber { get; set; }
    public decimal TotalScore { get; set; }
    public decimal ScheduleScore { get; set; }
    public decimal CapacityScore { get; set; }
    public decimal DistanceScore { get; set; }
    public decimal WorkloadScore { get; set; }
    public JsonDocument Explanation { get; set; } = null!;
    public string ModelVersion { get; set; } = string.Empty;
    public DateTimeOffset GeneratedAt { get; set; }
    public bool SelectedByAdmin { get; set; } = false;

    public Trip Trip { get; set; } = null!;
    public Driver Driver { get; set; } = null!;
}
