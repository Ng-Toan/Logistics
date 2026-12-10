using Logistics.Contracts.AiAssistant;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    private async Task<string> GroundRouteScopeAsync(string question, string answer, Guid conversation, CancellationToken ct)
    {
        var text = (question + " " + answer).ToLowerInvariant();
        if (!text.Contains("kho") && !text.Contains("xuất phát") && !text.Contains("depot")) return answer;
        if (!text.Contains("gồm")) return answer;
        var payload = await db.Set<AiConversationCard>().AsNoTracking()
            .Where(card => card.ConversationId == conversation && card.Kind == "TransportPlan" && card.Status == "Completed")
            .OrderByDescending(card => card.CreatedAt).Select(card => card.Payload).FirstOrDefaultAsync(ct);
        var plan = payload is null ? null : AiJson.Read<AiCardPayload>(payload).Plan;
        if (plan?.Plan.Origin is { } origin && AiJson.Write(origin.Context) != AiJson.Write(routeSuggestion.CompanyDepot)) plan = null;
        return RouteScopeAnswer(plan);
    }

    internal static string RouteScopeAnswer(AiTimePlan? scenario)
    {
        if (scenario?.Plan.Origin is not { } origin || origin.Leg is null)
            return "Chưa có căn cứ xác minh chặng xuất phát từ Kho. Thời gian giữa các điểm lấy/giao chưa gồm chặng từ Kho.";
        return $"Theo phương án {scenario.Id:N}, thời gian thực hiện giữa các điểm lấy/giao chưa gồm chặng xuất phát. " +
            $"Chặng riêng từ {origin.Context.Label}: {origin.Leg.DurationSeconds / 60:0.##} phút, {origin.Leg.DistanceMeters / 1000:0.##} km. " +
            (origin.OptimizationScope == "OriginAndServiceStops"
                ? "Số liệu so sánh tuyến hiện tại/đề xuất đã gồm chặng xuất phát này. "
                : "Chưa có so sánh thứ tự gồm chặng xuất phát. ") +
            "Giờ bắt đầu vẫn là bắt đầu bốc tại điểm lấy đầu; chưa chứng minh tài xế cụ thể đang ở Kho hoặc sẵn sàng đúng giờ.";
    }
}
