using System.Globalization;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class AiTimePlanCard(AiTimePlan value, int number, bool active = true)
{
    private bool Current => active && value.IsCurrentPolicy;
    public string Title => (value.Overrides.AreaOnly ? "Kiểm vùng phục vụ" :
        value.Kind == "Trial" ? $"Phương án thử {number}" : value.SourceType == "Request" ? $"Theo yêu cầu {number}" : $"Theo đề xuất {number}") +
        (value.SourceRequestCode is { } code ? $" · {code}" : "");

    public string Conclusion => !Current ? "Phương án đã hết hiệu lực; hãy tính lại theo chính sách hiện hành." :
        value.Assessment?.OptimizationOutcome == "Incomplete" ? "Chưa hoàn tất tối ưu; tuyến hiện tại chỉ để tham khảo." : value.Overrides.AreaOnly ? "Kết quả kiểm vùng theo từng điểm" :
        value.Plan.Outcome != "Calculated" || value.OriginalDeliveryDifferenceSeconds is null ? "Chưa đủ căn cứ đối chiếu giờ khách" :
        value.OriginalDeliveryDifferenceSeconds > 0 ? "Dự kiến trễ giờ khách" : "Dự kiến đáp ứng giờ khách";

    public string Overview => !Current || value.Overrides.AreaOnly ? "" :
        $"Bắt đầu {Time(value.Plan.StartAt)}\nHoàn tất dỡ {Time(value.Plan.CompletionAt)}\nHết chiếm lịch {Time(value.Plan.OccupiedUntil)}\n" +
        $"{Km(value.Assessment?.DistanceMeters)} · Di chuyển {Minutes(value.Plan.TravelSeconds)} · Bốc/dỡ {Minutes(value.Plan.HandlingSeconds)} · Dự phòng {Minutes(value.Plan.BufferSeconds)}\n" +
        OriginText + $"Hàng hóa: {(value.Assessment?.WeightKg is { } kg ? $"{kg:0.###} kg" : "Chưa đủ kg")}";

    public string OriginText => value.Plan.Origin is not { } origin
        ? "Thời gian/km thực hiện chỉ giữa điểm lấy/giao; chưa gồm từ Kho.\n"
        : $"Xuất phát: {origin.Context.Label} · {(origin.Context.Verified ? "Đã xác minh vị trí" : "Chưa xác minh danh tính/vị trí Kho")} · {origin.Context.VerificationSource ?? "Chưa có căn cứ xác minh"}\n" +
          $"Chặng xuất phát riêng: {Minutes(origin.Leg?.DurationSeconds)} · {Km(origin.Leg?.DistanceMeters)}\n" +
          $"Cần rời điểm xuất phát: {Time(origin.RequiredDepartureAt)} · Sẵn sàng: {Time(origin.Context.ReadyAt)}\n" +
          "Thời gian thực hiện/bốc dỡ chỉ tính giữa các điểm phục vụ; dự phòng cộng một lần. Kho mặc định chưa chứng minh vị trí tài xế.\n";
    public bool ShowTiming => Current && !value.Overrides.AreaOnly;
    public bool HasDriverDetails => DriverDetails.Count > 0;
    public string OriginSummary => !ShowTiming ? "" : value.Plan.Origin is { } origin
        ? $"0. Xuất phát tham chiếu · {origin.Context.Label}\n" +
          $"Cần rời lúc: {Time(origin.RequiredDepartureAt)}\n" +
          (origin.Context.Verified ? "Kho tham chiếu đã xác minh; vị trí tài xế được kiểm riêng." : "Chưa xác minh điểm xuất phát; chưa đủ căn cứ kết luận tài xế đáp ứng.")
        : "Chưa có căn cứ điểm xuất phát; thời gian/km chỉ giữa các điểm lấy/giao.";

    public string Schedule
    {
        get
        {
            if (!Current || value.Assessment is not { } assessment) return "";
            var points = assessment.Points;
            var order = value.Plan.Stops.Count > 0 ? value.Plan.Stops.Select(stop => stop.StopId).ToArray() :
                value.Assessment?.Route?.ProposedOrder ?? points.Select(point => point.StopId).ToArray();
            var summary = assessment.SummarizeArea(points.Count);
            var header = $"Vùng phục vụ · {summary.Total} điểm · {summary.Inside} trong vùng · {summary.Outside} ngoài vùng · {summary.Unknown} chưa đủ căn cứ";
            return string.Join("\n", order.Select(PointText).Prepend(header));

            string PointText(long id)
            {
                var point = points.Single(p => p.StopId == id);
                var timing = value.Plan.Stops.FirstOrDefault(stop => stop.StopId == id);
                var status = point.AreaStatus switch
                {
                    AiPlanAreaStatus.Inside => "Trong vùng",
                    AiPlanAreaStatus.Outside => "Ngoài vùng · xem điều kiện duyệt",
                    _ when !point.LocationConfirmed => "Chưa xác nhận vị trí",
                    _ => "Chưa đủ căn cứ kiểm vùng"
                };
                return $"{(point.Kind == "Pickup" ? "Lấy" : "Giao")} · {point.Address} · {status}" +
                    (timing?.HandlingStartAt is { } begin ? $"\n  {Time(begin)} → {Time(timing.DepartureAt)}" : "");
            }
        }
    }

    public string Comparisons
    {
        get
        {
            if (!Current || value.Overrides.AreaOnly) return "";
            var lines = new List<string>
            {
                $"Giờ khách yêu cầu gốc: {Time(value.OriginalDesiredDeliveryAt)}",
                $"So với giờ khách: {Difference(value.OriginalDeliveryDifferenceSeconds)}"
            };
            if (value.Overrides.DesiredDeliveryAt.HasValue)
            {
                lines.Add($"Giờ giao thử: {Time(value.Overrides.DesiredDeliveryAt)}");
                lines.Add($"So với giờ giao thử: {Difference(value.Plan.DeliveryDifferenceSeconds)}");
            }
            if (value.Assessment?.Route is { } route)
            {
                if (value.Assessment.ComparedScenarioId.HasValue)
                    lines.Add($"So sánh với phương án đã chọn · Bắt đầu {Time(value.Baseline.StartAt)} · Giao mong muốn {Time(value.Baseline.DesiredDeliveryAt)}");
                var points = value.Assessment.Points.ToDictionary(point => point.StopId);
                string Sequence(IReadOnlyList<long> ids) => string.Join(" → ", ids.Select(id =>
                    points.TryGetValue(id, out var point) ? point.Address.Split(',')[0] : "Điểm vận chuyển"));
                lines.Add(value.Plan.Origin?.OptimizationScope == "OriginAndServiceStops"
                    ? "Phạm vi so sánh: từ Kho qua lấy/giao; chặng tiếp/kết thúc kiểm khả thi riêng."
                    : "Phạm vi so sánh: chỉ giữa các điểm lấy/giao; chưa gồm từ Kho.");
                lines.Add($"Tuyến hiện tại · {Km(route.OriginalMeters)} · {Minutes(route.OriginalSeconds)}\n{Sequence(route.OriginalOrder)}");
                if (route.Improved)
                {
                    lines.Add($"Tuyến đề xuất · {Km(route.ProposedMeters)} · {Minutes(route.ProposedSeconds)}\n{Sequence(route.ProposedOrder)}");
                    lines.Add($"Di chuyển {Difference(route.DurationDeltaSeconds)}. Quãng đường {DistanceDifference(route.DistanceDeltaMeters)}.");
                }
                else lines.Add("Giữ thứ tự hiện tại");
            }
            if (value.Assessment?.RouteNote is { } note) lines.Add(note);
            return string.Join("\n", lines);
        }
    }

    public string DriverText
    {
        get
        {
            if (!Current || value.Overrides.AreaOnly || value.Assessment is not { DriverOutcome: not "NotChecked" } assessment)
                return "";
            var summary = assessment.DriverOutcome switch
            {
                "Eligible" => "Có ứng viên đáp ứng các điều kiện đã kiểm",
                "NoDrivers" => "Chưa có hồ sơ tài xế để đánh giá",
                "NoEligibleDrivers" => "Không có tài xế đáp ứng phương án này",
                _ => "Chưa đủ căn cứ kết luận khả năng đáp ứng"
            };
            return $"{summary}\nCó ca bao phủ thực hiện: {assessment.ShiftCoveredCount} · Ngoài ca: {assessment.OutsideShiftCount}\nĐã đánh giá: {assessment.DriverCount}\n" +
                $"Đáp ứng: {assessment.Drivers.Count(d => d.Outcome == "Eligible")} · Không đáp ứng: {assessment.Drivers.Count(d => d.Outcome == "Ineligible")} · Chưa đủ căn cứ: {assessment.Drivers.Count(d => d.Outcome == "InsufficientData")}\n" +
                $"Kiểm tra: {Time(assessment.DriversCheckedAt)}\nChưa phân công hoặc giữ lịch";
        }
    }

    public IReadOnlyList<AiPlanDriver> EligibleDrivers => Current ? value.Assessment?.Drivers.Where(d => d.Outcome == "Eligible").ToArray() ?? [] : [];
    public IReadOnlyList<string> DriverDetails => Current ? value.Assessment?.Drivers.Where(d => d.Outcome != "Eligible")
        .Select(d => $"{d.Name} ({d.Code}) · {DriverStatus(d.Outcome)}\n" + string.Join("\n", d.Reasons.Distinct().Select(r => "• " + r))).ToArray() ?? [] : [];
    public IReadOnlyList<AiPreviewPoint> RoutePoints => !Current || value.Assessment is not { } a ? [] :
        (value.Plan.Stops.Count > 0 ? value.Plan.Stops.Select(s => s.StopId) : a.Points.Select(p => p.StopId)).Select((id, i) =>
        {
            var point = a.Points.Single(p => p.StopId == id); var stop = value.Plan.Stops.FirstOrDefault(s => s.StopId == id);
            var shortName = point.Address.Split(',')[0];
            return new AiPreviewPoint($"{i + 1}. {(point.Kind == "Pickup" ? "Lấy" : "Giao")} · {shortName}", point.Address,
                $"Đến: {Time(stop?.ArrivalAt)}\nBắt đầu: {Time(stop?.HandlingStartAt)}\nHoàn tất: {Time(stop?.DepartureAt)}",
                point.AreaStatus == AiPlanAreaStatus.Inside ? "Trong vùng" : point.AreaStatus == AiPlanAreaStatus.Outside ? "Ngoài vùng · xem điều kiện duyệt" : "Chưa đủ căn cứ kiểm vùng", "", []);
        }).ToArray();
    public string Start => Current ? "Bắt đầu bốc: " + Time(value.Plan.StartAt) : "";
    public string Finish => Current ? "Hoàn tất dỡ: " + Time(value.Plan.CompletionAt) : "";
    public string Occupied => Current ? "Hết chiếm lịch: " + Time(value.Plan.OccupiedUntil) : "";
    public string Metrics => Current ? $"Giữa các điểm lấy/giao: {Km(value.Assessment?.DistanceMeters)}\nDi chuyển: {Minutes(value.Plan.TravelSeconds)} · Bốc/dỡ: {Minutes(value.Plan.HandlingSeconds)}\nDự phòng: {Minutes(value.Plan.BufferSeconds)} · " +
        (value.Assessment?.WeightKg is { } kg ? $"Tổng {kg:0.###} kg" : "Tổng kg chưa đầy đủ") : "";

    public string Notes => !Current ? "" : string.Join("\n", value.Plan.Issues.Select(issue => issue.Message)
        .Concat(value.Overrides.AreaOnly ? ["Chỉ kiểm vùng phục vụ."] : value.UncheckedConditions)
        .Concat(value.Overrides.HasOverrides ? ["Giờ thử chưa được khách đồng ý và chưa thay đổi hồ sơ."] : [])
        .Where(message => !string.IsNullOrWhiteSpace(message)).Distinct());

    public string Technical => $"Phương án {value.Id:N}\nNguồn v{value.SourceVersion} · {value.SourceFingerprint}\n" +
        (value.Overrides.ScenarioId is { } reference ? $"Tham chiếu phương án {reference:N}\n" : "") +
        (value.Assessment is { } comparison ? $"Tối ưu: {comparison.OptimizationOutcome} · So sánh: {comparison.ComparedScenarioId}\n" : "") +
        $"Căn cứ {value.Plan.Basis} · Chính sách v{value.Plan.PolicyVersion}" +
        (value.Assessment is { } a ? $"\nGọi tuyến {a.RoutingCalls} · Ma trận {a.MatrixCalls}\n" +
            string.Join("\n", a.Points.Select(point => $"#{point.StopId} · {point.Address}" +
                (point.BoundaryVersion is { } boundary ? $" · vùng {boundary}" : ""))) : "");

    public string Text => string.Join("\n", new[] { Conclusion, Overview, Schedule, Comparisons, DriverText, Notes }.Where(part => part.Length > 0));
    private static string DriverStatus(string status) => status == "Eligible" ? "Đáp ứng" :
        status == "Ineligible" ? "Không đáp ứng" : "Chưa đủ dữ kiện";
    private static string Time(DateTimeOffset? value) => value?.ToOffset(TimeSpan.FromHours(7))
        .ToString("dd/MM/yyyy HH:mm:ss 'UTC+7'", CultureInfo.InvariantCulture) ?? "Chưa có";
    private static string Minutes(double? seconds)
    {
        if (seconds is not { } duration) return "Chưa đủ căn cứ";
        var minutes = (long)Math.Round(duration / 60);
        return minutes >= 60 ? $"{minutes / 60} giờ {minutes % 60} phút" : $"{minutes} phút";
    }
    private static string Km(double? meters) => meters is { } distance ? $"{distance / 1000:0.###} km" : "Chưa đủ km";
    private static string DistanceDifference(double meters) => meters == 0 ? "giữ nguyên" : $"{(meters < 0 ? "giảm" : "tăng")} {Km(Math.Abs(meters))}";
    private static string Difference(double? seconds) => seconds is null ? "Chưa đủ căn cứ" : seconds == 0 ? "Đúng mốc" :
        $"{(seconds < 0 ? "Sớm hơn" : "Trễ hơn")} {Minutes(Math.Abs(seconds.Value))}";
}
