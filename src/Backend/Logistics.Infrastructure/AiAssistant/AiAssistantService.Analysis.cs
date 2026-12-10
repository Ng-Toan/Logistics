using System.Text.Json;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    private async Task<AiTimePlan[]> CurrentAnalysisPlansAsync(AiConversation c, AiProposal? proposal, CancellationToken ct)
    {
        var cards = await db.Set<AiConversationCard>().AsNoTracking().Where(k => k.ConversationId == c.Id && k.Kind == "TransportPlan")
            .OrderBy(k => k.Position).ToArrayAsync(ct);
        var sources = await CurrentPlanSourcesAsync(c.RequestId, cards, ct);
        return cards.Where(card => CardStatus(card, proposal, c.RequestVersion, sources) == "Completed")
            .Select(card => AiJson.Read<AiCardPayload>(card.Payload).Plan!).Where(plan => plan is not null)
            .Where(plan => plan.Plan.Origin is null || AiJson.Write(plan.Plan.Origin.Context) == AiJson.Write(routeSuggestion.CompanyDepot))
            .DistinctBy(plan => plan.Id).ToArray();
    }

    private async Task<JsonElement> AnalyzeTransportAsync(AiConversation c, Guid lease, JsonElement args, CancellationToken ct)
    {
        var task = args.GetProperty("action").GetString()!;
        var source = args.GetProperty("source").GetString()!;
        var proposal = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == c.Id, ct);
        RequestSource? request = null;
        if (source == "Request")
        {
            var matches = await RequestSourcesAsync(c, RequestCodeArgument(args), ct);
            if (matches.Length != 1) return MissingRequest(matches);
            request = matches[0];
        }
        else if (proposal is not { Status: "Prepared" } || c.RequestId.HasValue)
            return AiJson.Element(new { error = "AnalysisSourceUnavailable", source, guidance = "Chưa có đề xuất đang soạn trong cuộc trao đổi này; hỏi Admin nguồn muốn phân tích." });

        var available = (await CurrentAnalysisPlansAsync(c, proposal, ct)).Where(plan => plan.SourceType == source &&
            (request is null ? plan.SourceVersion == proposal!.Version && plan.SourceFingerprint == proposal.Fingerprint :
                plan.SourceRequestId == request.Id && plan.SourceVersion == request.Version && plan.SourceRequestCode == request.Code))
            .Where(plan => !plan.Overrides.AreaOnly).ToArray();
        Guid? scenarioId = args.TryGetProperty("scenarioId", out var reference) ? reference.GetGuid() : null;
        if (scenarioId.HasValue && available.All(plan => plan.Id != scenarioId)) return ScenarioReferenceUnavailable();
        if (!scenarioId.HasValue && task is "Review" or "Drivers" or "Optimize")
        {
            if (available.Length > 1) return AiJson.Element(new { error = "AnalysisScenarioAmbiguous", task, source,
                scenarios = available.Select(plan => new { plan.Id, plan.Kind, plan.Plan.StartAt, plan.Plan.DesiredDeliveryAt }),
                guidance = "Có nhiều phương án còn hiệu lực. Hỏi Admin muốn xem/kiểm phương án nào, không tự chọn." });
            scenarioId = available.SingleOrDefault()?.Id;
        }
        if (task == "Review")
        {
            if (!scenarioId.HasValue) return AiJson.Element(new { error = "AnalysisPlanUnavailable", task, source,
                guidance = "Chưa có phương án còn hiệu lực. Nếu Admin muốn tính, gọi Calculate/Optimize theo nguồn hiện hành; nếu không rõ thì hỏi lại. Không cần mã yêu cầu cho proposal." });
            var plan = available.Single(p => p.Id == scenarioId);
            var card = await db.Set<AiConversationCard>().AsNoTracking().Where(k => k.ConversationId == c.Id && k.Kind == "TransportPlan")
                .OrderBy(k => k.Position).ToArrayAsync(ct);
            var target = card.Last(k => AiJson.Read<AiCardPayload>(k.Payload).Plan?.Id == plan.Id);
            return AiJson.Element(new { task, source, planAction = new AiVerifiedPlanAction(task, plan.Id, target.Id, source, plan.SourceVersion),
                plan = plan.Plan, assessment = ModelPlanAssessment(plan.Assessment), providerCalls = 0,
                guidance = "Đây là phương án đã lưu trong hội thoại, không phải tính mới. UI dẫn tới đúng thẻ cũ; đánh giá tài xế nếu có chỉ đúng tại thời điểm đã kiểm." });
        }
        var checkDrivers = task == "Drivers" || args.TryGetProperty("checkDrivers", out var requestedDrivers) && requestedDrivers.GetBoolean();
        var input = new AiPlanPreviewInput(SuggestOrder: task == "Optimize", CheckDrivers: checkDrivers, ScenarioId: scenarioId);
        return await PreviewScenarioToolAsync(c, lease, input, request?.Code, ct);
    }
}
