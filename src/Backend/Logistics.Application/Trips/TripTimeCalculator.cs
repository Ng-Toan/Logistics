using Logistics.Contracts.Trips;

namespace Logistics.Application.Trips;

// Pure calculation: provider and persistence are deliberately outside this class.
public static class TripTimeCalculator
{
    public const int PolicyVersion = PlanningPolicy.CurrentVersion;
    public const double BufferSeconds = 1800;
    public static double? HandlingSeconds(decimal? weightKg) => weightKg switch
    {
        > 0 and < 500 => 1200,
        >= 500 and < 1000 => 1800,
        >= 1000 and < 1500 => 2400,
        >= 1500 and <= 2500 => 3600,
        _ => null
    };

    public static PlanningResult Calculate(string basis, IReadOnlyList<(long Id, string Kind, decimal? Weight)> stops,
        IReadOnlyList<PlannedLeg> legs, DateTimeOffset? start, DateTimeOffset? desired, string source)
    {
        var issues = new List<PlanningIssue>();
        if (stops.Count < 2 || stops.Select(s => s.Id).Distinct().Count() != stops.Count
            || stops[0].Kind != "Pickup" || stops[^1].Kind != "Delivery"
            || stops.Any(s => s.Kind is not ("Pickup" or "Delivery"))
            || stops.SkipWhile(s => s.Kind == "Pickup").Any(s => s.Kind == "Pickup"))
            issues.Add(new("StopOrder", "Phải thực hiện hết điểm lấy trước điểm giao theo thứ tự đã chọn."));
        foreach (var s in stops)
            if (HandlingSeconds(s.Weight) is null)
                issues.Add(new("HandlingWeight", $"Điểm {s.Id}: cần khối lượng trên 0 và trong bảng đến 2.500 kg để tính bốc/dỡ."));
        if (legs.Count != stops.Count - 1 || legs.Where((l, i) => i + 1 >= stops.Count
            || l.FromStopId != stops[i].Id || l.ToStopId != stops[i + 1].Id
            || !double.IsFinite(l.DurationSeconds) || l.DurationSeconds < 0
            || !double.IsFinite(l.DistanceMeters) || l.DistanceMeters < 0).Any())
            issues.Add(new("RouteLegs", "Thiếu hoặc sai dữ liệu chặng tuyến."));
        if (issues.Count > 0) return Incomplete(basis, desired, issues);
        var handling = stops.Sum(s => HandlingSeconds(s.Weight)!.Value);
        var travel = legs.Sum(l => l.DurationSeconds);
        try
        {
            var duration = TimeSpan.FromSeconds(handling + travel);
            start ??= desired?.Subtract(duration);
            var cursor = start;
            var results = new List<PlannedStop>();
            for (var i = 0; i < stops.Count; i++)
            {
                if (i > 0) cursor = cursor?.AddSeconds(legs[i - 1].DurationSeconds);
                var arrival = cursor;
                cursor = cursor?.AddSeconds(HandlingSeconds(stops[i].Weight)!.Value);
                results.Add(new(stops[i].Id, stops[i].Kind, stops[i].Weight!.Value,
                    HandlingSeconds(stops[i].Weight)!.Value, arrival, arrival, cursor));
            }
            if (desired is null) issues.Add(new("NoDesiredDelivery", "Chưa có giờ giao mong muốn để đối chiếu; chưa xác nhận khách linh hoạt hoặc đồng ý."));
            if (start is null) issues.Add(new("NoAnchor", "Chỉ tính thời lượng; chưa có mốc để kiểm ca/lịch."));
            return new("Calculated", basis, issues, results, legs, source, travel, handling, BufferSeconds,
                start, cursor, cursor?.AddSeconds(BufferSeconds), desired,
                desired is { } d && cursor is { } c ? (c - d).TotalSeconds : null, PolicyVersion);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        { return Incomplete(basis, desired, [new("TimeRange", "Mốc thời gian vượt giới hạn dữ liệu.")]); }
    }

    public static PlanningResult Incomplete(string basis, DateTimeOffset? desired, IReadOnlyList<PlanningIssue> issues)
        => new("InsufficientData", basis, issues, [], [], null, null, null, BufferSeconds, null, null, null, desired, null, PolicyVersion);

    public static bool Overlaps(DateTimeOffset start, DateTimeOffset end, DateTimeOffset otherStart, DateTimeOffset otherEnd)
        => start < otherEnd && otherStart < end;
    public static bool FitsShift(DateTimeOffset start, DateTimeOffset completion, DateTimeOffset shiftStart, DateTimeOffset shiftEnd)
        => shiftStart <= start && completion <= shiftEnd;
}
