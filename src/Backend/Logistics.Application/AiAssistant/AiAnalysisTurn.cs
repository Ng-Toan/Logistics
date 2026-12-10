using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Logistics.Application.AiAssistant;

// A conversational consistency guard, never a dispatcher or authorization decision.
// The model still chooses structured actions/sources; weak cues only request one correction.
public sealed class AiAnalysisTurn(string question, bool hasSource)
{
    public string? Task { get; private set; } = Hint(question);
    // A different, unidentified dossier must be resolved by the model, not replaced by
    // the proposal merely because this conversation happens to contain one.
    private readonly bool currentSource = !new[] { "yeu cau khac", "ho so khac", "don khac" }.Any(Plain(question).Contains);
    private readonly bool needsOptimization = Plain(question).Contains("toi uu");
    private readonly bool needsDrivers = Hint(question) == "Drivers";
    public string? ActualAction { get; private set; }
    public bool Expected => hasSource && currentSource && Task is not null;
    public bool HasResult { get; private set; }
    public bool RequestedTaskCompleted { get; private set; }
    public bool Attempted { get; private set; }
    private bool calculationComplete, driversChecked, optimizationComplete;
    private string? driverOutcome;
    public bool CanRepair { get; private set; } = true;
    public const string Failure = "Chưa hoàn tất phân tích cho nội dung đang trao đổi. Dữ kiện vẫn được giữ; bạn có thể thử lại lượt này. Không cần tạo nháp chỉ để phân tích.";
    public void Observe(string name, JsonElement args, JsonElement result)
    {
        if (name is not ("analyze_transport" or "preview_transport_plan")) return;
        Attempted = true;
        if (args.ValueKind != JsonValueKind.Object) return;
        var mismatch = WrongAnalysisTool(name, args);
        if (name == "analyze_transport" && args.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String
            && action.GetString() is "Calculate" or "Optimize" or "Review" or "Drivers") ActualAction = action.GetString();
        else if (args.TryGetProperty("checkDrivers", out var drivers) && drivers.ValueKind == JsonValueKind.True) ActualAction = "Drivers";
        else ActualAction = "Calculate";
        Task ??= ActualAction;
        if (!result.TryGetProperty("error", out _) && result.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object)
        {
            HasResult = true;
            calculationComplete = plan.TryGetProperty("outcome", out var outcome) && outcome.GetString() == "Calculated";
            driverOutcome = result.TryGetProperty("assessment", out var assessment) && assessment.ValueKind == JsonValueKind.Object &&
                assessment.TryGetProperty("driverOutcome", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() : null;
            driversChecked = driverOutcome is "Eligible" or "NoDrivers" or "NoEligibleDrivers" ||
                driverOutcome == "InsufficientData" && assessment.TryGetProperty("drivers", out var candidates)
                    && candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0;
            optimizationComplete = assessment.ValueKind == JsonValueKind.Object &&
                assessment.TryGetProperty("optimizationOutcome", out var optimization) && optimization.ValueKind == JsonValueKind.String &&
                optimization.GetString() == "Completed" && assessment.TryGetProperty("route", out var comparison) && comparison.ValueKind == JsonValueKind.Object;
            RequestedTaskCompleted = !mismatch && calculationComplete && (!(needsDrivers || Task == "Drivers") || driversChecked) &&
                (!(needsOptimization || Task == "Optimize") || optimizationComplete);
        }
    }
    // Check before execution: Review must never silently pay for a new calculation.
    public bool WrongAnalysisTool(string name, JsonElement args)
    {
        if (!Expected || name is not ("analyze_transport" or "preview_transport_plan") || args.ValueKind != JsonValueKind.Object) return false;
        var action = name == "analyze_transport" && args.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
            ? a.GetString() : "Calculate";
        if (action is not ("Calculate" or "Optimize" or "Review" or "Drivers")) return false;
        var checksDrivers = action == "Drivers" || args.TryGetProperty("checkDrivers", out var d) && d.ValueKind == JsonValueKind.True;
        var optimizes = action == "Optimize" || args.TryGetProperty("suggestOrder", out var o) && o.ValueKind == JsonValueKind.True;
        return Task == "Review" ? action != "Review" : action == "Review" ||
            (needsDrivers || Task == "Drivers") && !checksDrivers || (needsOptimization || Task == "Optimize") && !optimizes;
    }
    public bool WrongDraftTool(string name) => (Expected || Attempted) && name is "present_request_result" or "create_request_draft" or "prepare_request_draft";
    public bool RejectText(string answer)
    {
        var text = Plain(answer);
        var falseDraftPrecondition = text.Contains("tao nhap truoc") && text.Contains("phan tich");
        var assertsPrerequisite = !text.TrimEnd().EndsWith('?') &&
            (text.Contains("truoc") || text.Contains("khong the") || text.Contains("chua the"));
        var codeRefusal = hasSource && currentSource && (falseDraftPrecondition || Expected && assertsPrerequisite) && (text.Contains("requestcode") || text.Contains("ma req") || text.Contains("ma yeu cau"))
            && !new[] { "khong can", "khong bat buoc", "khong phai", "khong yeu cau" }.Any(text.Contains)
            && new[] { "can", "chua co", "phai", "khong the", "tao nhap truoc" }.Any(text.Contains);
        var claimedCalculation = new[] { "da tinh", "da toi uu", "da lap phuong an" }.Any(text.Contains);
        var claimedOptimization = new[] { "da toi uu", "toi uu xong", "hoan tat toi uu" }.Any(text.Contains) && !text.Contains("chua");
        var claimedKeepOrder = (Task == "Optimize" || needsOptimization) && text.Contains("giu thu tu hien tai");
        var claimedDrivers = new[] { "da kiem tra tai xe", "da kiem ung vien" }.Any(text.Contains);
        var deniedDrivers = new[] { "khong co tai xe", "khong co ung vien" }.Any(text.Contains)
            && !new[] { "chua the ket luan", "khong the ket luan", "neu " }.Any(text.Contains) && !text.TrimEnd().EndsWith('?');
        var onlyDraftReminder = text.Contains("xac nhan") && text.Contains("nhap") &&
            !new[] { "tuyen", "phuong an", "tai xe", "ung vien", "khoi luong", "toa do" }.Any(text.Contains);
        return codeRefusal || (Task is not null || Attempted) &&
            ((claimedOptimization || claimedKeepOrder) && !optimizationComplete || claimedCalculation && (!calculationComplete || Task == "Review" && ActualAction != "Review") || claimedDrivers && (!driversChecked || Task == "Review")
                || deniedDrivers && driverOutcome is not ("NoDrivers" or "NoEligibleDrivers") || onlyDraftReminder) ||
            !HasResult && Expected && new[] { "xac nhan", "tao nhap truoc", "tao ban nhap truoc" }.Any(text.Contains);
    }
    public bool Repair() { if (!CanRepair) return false; CanRepair = false; return true; }
    public string Correction => JsonSerializer.Serialize(new
    {
        error = "AnalysisTaskMismatch", task = Task ?? "ResolveCurrentTask", source = "UseCurrentContext",
        guidance = "Đọc tác vụ Admin và nguồn hiện hành trong context. Proposal chưa lưu vẫn phân tích được, không cần mã yêu cầu. " +
            "Dùng analyze_transport với action/source/scenario phù hợp; Review chỉ đọc thẻ có sẵn, không tính lại. " +
            "Thiếu dữ kiện hoặc nhiều nguồn/phương án chưa rõ thì hỏi chính xác. Không lấy thẻ xác nhận nháp làm kết quả phân tích. " +
            "Không báo đã tính/kiểm tài xế nếu chưa có kết quả backend. Chỉ một lần sửa trong budget hiện có."
    });
    private static string? Hint(string value)
    {
        var t = Plain(value);
        if (new[] { "khong tinh", "dung tinh", "khong kiem tra tai xe", "khong toi uu" }.Any(t.Contains)) return null;
        if (new[] { "soan yeu cau", "tao yeu cau", "tao ban nhap", "tao nhap" }.Any(t.Contains)
            && !new[] { "truoc khi", "chua tao", "khong tao", "khong can tao" }.Any(t.Contains)) return null;
        // These hints don't execute tools or grant writes. Structured tool selection handles other wording.
        if ((t.Contains("tai xe") || t.Contains("ung vien")) &&
            new[] { "nao", "kiem", "co ", "tim ", "phu hop", "danh gia", "thu" }.Any(t.Contains)) return "Drivers";
        if (!(t.Contains("tuyen") || t.Contains("phuong an") || t.Contains("lo trinh"))) return null;
        if (t.Contains("xem lai") || t.Contains("vua tinh") || t.Contains("mo lai")) return "Review";
        if (t.Contains("toi uu")) return "Optimize";
        if (t.Contains("tinh") || t.Contains("toi uu") || t.Contains("kiem tra") || t.Contains("thu")) return "Calculate";
        return null;
    }
    private static string Plain(string value) => string.Concat(value.Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant().Replace('đ', 'd');
}
