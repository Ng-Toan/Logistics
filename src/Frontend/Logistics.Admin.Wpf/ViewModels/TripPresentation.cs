using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.ViewModels;

public static class TripPresentation
{
    public static string Time(DateTimeOffset? value) => value?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm:ss") ?? "—";
    public static string Duration(double? seconds) => seconds is { } s ? $"{s / 60:0.##} phút" : "Chưa có dữ liệu";
    public static string Status(string value) => value switch
    {
        "WaitingAssignment" => "Chờ phân công", "Assigned" => "Đã phân công", "InProgress" => "Đang thực hiện",
        "Paused" => "Tạm dừng", "AwaitingReconciliation" => "Chờ đối soát", "Completed" => "Đã hoàn thành", _ => value
    };
}

public sealed record DriverCandidateRow(DriverPlanningResult Source)
{
    public long DriverId => Source.DriverId;
    public string Code => Source.DriverCode;
    public string Name => Source.Name;
    public string Vehicle => Source.VehicleTypeName ?? "Chưa có loại xe";
    public bool Valid => Source.Outcome is "Eligible" or "Ineligible" or "InsufficientData"
        && Source.DriverId>0 && !string.IsNullOrWhiteSpace(Source.DriverCode) && Source.Issues is not null && Source.Connections is not null
        && Source.Conditions is {Count:>0} checks && checks.All(c=>c is not null && !string.IsNullOrWhiteSpace(c.Code)
            && !string.IsNullOrWhiteSpace(c.Message) && c.Values is not null && c.Resources is not null && c.Outcome is "Passed" or "Failed" or "InsufficientData"
            && c.Values.All(v=>v is not null && !string.IsNullOrWhiteSpace(v.Name) && !string.IsNullOrWhiteSpace(v.Unit))
            && c.Resources.All(r=>r is not null && r.Id>0 && !string.IsNullOrWhiteSpace(r.Code) && !string.IsNullOrWhiteSpace(r.Kind)))
        && Source.Connections.All(c=>c is not null && c.TripId>0 && !string.IsNullOrWhiteSpace(c.TripCode)
            && c.Direction is "Previous" or "Next" && c.Outcome is "Passed" or "Failed" or "InsufficientData"
            && (c.Outcome=="InsufficientData" || c.TravelSeconds is >=0 && double.IsFinite(c.TravelSeconds.Value) && c.AvailableSeconds is not null && double.IsFinite(c.AvailableSeconds.Value) && c.DepartureAt is not null && c.ArrivalAt is not null))
        && new[]{"AccountRole","AccountStatus","PasswordChange","Employment","Vehicle","WeightCapacity","VolumeCapacity","License","Shift","RequestStatus","RequestApproval","ContractDeposit","TripState"}.All(code=>checks.Any(c=>c.Code==code))
        && checks.Any(c=>c.Code is "Plan" or "PlanMissingOrStale")
        && checks.Any(c=>c.Code is "Connections" or "ConnectionTime" or "PreviousConnection" or "NextConnection" or "PreviousWorkAmbiguous")
        && DriverEvaluation.Aggregate(checks)==Source.Outcome && (Source.Outcome!="Eligible" || Source.Issues.Count==0);
    public bool Eligible => Valid && Source.Outcome == "Eligible";
    public string Outcome => !Valid ? "Phản hồi không hợp lệ" : Source.Outcome switch { "Eligible" => "Đủ điều kiện", "Ineligible" => "Không đáp ứng", "InsufficientData"=>"Chưa đủ dữ liệu", _ => "Phản hồi không hợp lệ" };
    public string Summary => !Valid ? "Thiếu hoặc sai cấu trúc đánh giá" : $"{Source.Conditions!.Count(c=>c.Outcome=="Failed")} không đạt · {Source.Conditions!.Count(c=>c.Outcome=="InsufficientData")} cần bổ sung";
    public string InvalidExplanation => Valid ? "" : "Chưa nhận được kết quả đánh giá hợp lệ, đầy đủ. Hãy làm mới; nếu vẫn lỗi, liên hệ quản trị. Chưa thể xác nhận phân công.";
    public string Failed => Group("Failed","Không có điều kiện không đáp ứng được trả về.");
    public string Missing => Group("InsufficientData","Không có mục cần bổ sung được trả về.");
    public string Passed => Group("Passed","Chưa có điều kiện đã đáp ứng được trả về.");
    private string Group(string outcome,string empty)=>!Valid ? "Chưa thể trình bày nhóm điều kiện vì phản hồi thiếu hoặc không hợp lệ."
        : string.Join("\n\n",Source.Conditions!.Where(c=>c.Outcome==outcome).Select(Describe)) is {Length:>0} result ? result : empty;
    private static string Describe(DriverCondition condition)=>"• "+condition.Message
        +string.Concat(condition.Values.Select(v=>$"\n  {v.Name}: {(v.Actual is null ? "Chưa có dữ liệu" : $"{v.Actual:0.###} {v.Unit}")} / giới hạn {(v.Limit is null ? "Chưa có dữ liệu" : $"{v.Limit:0.###} {v.Unit}")}"))
        +(condition.RequiredStartAt is null ? "" : $"\n  Khoảng cần kiểm: {TripPresentation.Time(condition.RequiredStartAt)} → {TripPresentation.Time(condition.RequiredEndAt)}")
        +(condition.ReferenceStartAt is null ? "" : $"\n  Ca công bố ({condition.ReferenceType switch {"Morning"=>"Ca sáng","Afternoon"=>"Ca chiều","Night"=>"Ca đêm",_=>"Theo lịch"}}): {TripPresentation.Time(condition.ReferenceStartAt)} → {TripPresentation.Time(condition.ReferenceEndAt)}")
        +string.Concat(condition.Resources.Select(r=>$"\n  {r.Code}"+(r.Kind=="Trip" ? $" · {TripPresentation.Status(r.Status??"")}" : "")))
        +(string.IsNullOrWhiteSpace(condition.Guidance) ? "" : "\n  Xử lý: "+condition.Guidance);
    public string Reasons => !Valid ? InvalidExplanation : string.Join("\n",Source.Conditions!.Where(c=>c.Outcome!="Passed").Select(Describe));
    public IReadOnlyList<EvaluationResource> RelatedTrips => Valid ? Source.Conditions!.SelectMany(c=>c.Resources).Where(r=>r.Kind=="Trip").DistinctBy(r=>r.Id).ToArray() : [];
    public string Shift => Source.CoveringShiftId is null ? "Chưa có ca bao phủ được backend xác nhận."
        : $"Ca #{Source.CoveringShiftId} · {Source.CoveringShiftType switch { "Morning" => "Ca sáng", "Afternoon" => "Ca chiều", "Night" => "Ca đêm", _ => "Ca công bố" }}\n{TripPresentation.Time(Source.CoveringShiftStartAt)} → {TripPresentation.Time(Source.CoveringShiftEndAt)}";
    public string Connections => !Valid ? "Chưa có phản hồi nối tiếp hợp lệ."
        : Source.Connections.Count == 0 ? string.Join("\n",Source.Conditions!.Where(c=>c.Code is "PreviousConnection" or "NextConnection" or "Connections" or "OtherPlanMissing" or "PreviousWorkAmbiguous").Select(c=>c.Message))
        : string.Join("\n\n", Source.Connections.Select(c => $"{c.TripCode ?? $"Chuyến #{c.TripId}"} · {(c.Direction == "Previous" ? "Chuyến trước" : "Chuyến sau")}\n" +
            $"{c.TimeBasis switch { "ActualCompletion" => "Hoàn tất thực tế", "PlannedOccupiedUntil" => "Hết chiếm lịch theo kế hoạch", _ => "Chưa đủ căn cứ hoàn tất" }}: {TripPresentation.Time(c.DepartureAt)}\n" +
            $"Cần di chuyển: {TripPresentation.Duration(c.TravelSeconds)} · Có sẵn: {TripPresentation.Duration(c.AvailableSeconds)}" +
            (c.ShortfallSeconds is >0 ? $" · Thiếu: {TripPresentation.Duration(c.ShortfallSeconds)}" : "")+
            (c.ArrivalAt is null ? "" : $"\nCần đến: {TripPresentation.Time(c.ArrivalAt)}")+
            (c.FromTripStopId is null ? "" : $"\nĐiểm kết thúc #{c.FromTripStopId} · {c.FromLatitude:0.######}, {c.FromLongitude:0.######}")+
            (c.ToLatitude is null ? "" : $"\nĐiểm đến: {c.ToLatitude:0.######}, {c.ToLongitude:0.######}")));
}

public sealed record AssignmentHistoryRow(TripAssignmentHistory Source)
{
    public string Driver => Source.DriverName;
    public string Assigned => TripPresentation.Time(Source.AssignedAt);
    public string Status => Source.IsCurrent ? "Phân công hiện tại" : "Đã kết thúc";
    public long Id => Source.AssignmentId;
}

public sealed record PlanPresentation(PlanningResult Source)
{
    public string Start => TripPresentation.Time(Source.StartAt);
    public string Completion => TripPresentation.Time(Source.CompletionAt);
    public string Occupied => TripPresentation.Time(Source.OccupiedUntil);
    public string Travel => TripPresentation.Duration(Source.TravelSeconds);
    public string Handling => TripPresentation.Duration(Source.HandlingSeconds);
    public string Buffer => TripPresentation.Duration(Source.BufferSeconds);
    public string Desired => TripPresentation.Time(Source.DesiredDeliveryAt);
    public string Comparison => Source.DeliveryDifferenceSeconds is { } difference
        ? difference == 0 ? "Trùng giờ hoàn tất khách mong muốn."
            : $"{(difference > 0 ? "Muộn hơn" : "Sớm hơn")} giờ khách mong muốn {TripPresentation.Duration(Math.Abs(difference))}. Chưa thay thế việc thống nhất với khách."
        : "Chưa có giờ giao mong muốn để đối chiếu; không mặc định khách linh hoạt hoặc đồng ý.";
    public string Issues => string.Join("\n", Source.Issues.Select(i => "• " + i.Message));
}
