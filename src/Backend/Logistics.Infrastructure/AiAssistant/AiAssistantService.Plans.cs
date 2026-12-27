using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    private static IEnumerable<AiTimePlan> RequestCardPlans(IEnumerable<AiConversationCard> cards) =>
        cards.Where(k => k.Kind == "TransportPlan").Select(k => AiJson.Read<AiCardPayload>(k.Payload).Plan)
            .OfType<AiTimePlan>().Where(p => p.SourceType == "Request");

    private async Task<Dictionary<long, RequestSource>> CurrentPlanSourcesAsync(long? linkedRequest, AiConversationCard[] cards, CancellationToken ct)
    {
        var ids = RequestCardPlans(cards).Select(p => p.SourceRequestId).Append(linkedRequest)
            .OfType<long>().Distinct().ToArray();
        return ids.Length == 0 ? [] : await VisibleRequests().Where(r => ids.Contains(r.Id))
            .Select(r => new RequestSource(r.Id, r.RequestCode, r.RowVersion)).ToDictionaryAsync(r => r.Id, ct);
    }

    private async Task<bool> TurnPlanSourcesAreCurrentAsync(Guid conversation, Guid turn, CancellationToken ct,
        IReadOnlyList<Logistics.Application.AiAssistant.AiInvocation>? records = null)
    {
        var references = (records ?? []).Where(i => i.PlanAction is not null).Select(i => i.PlanAction!.CardId).Distinct().ToArray();
        var cards = await db.Set<AiConversationCard>().AsNoTracking().Where(k => k.ConversationId == conversation && (k.TurnId == turn || references.Contains(k.Id)) &&
            k.Kind == "TransportPlan").ToArrayAsync(ct);
        var proposal = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == conversation, ct);
        var sources = RequestCardPlans(cards).Where(p => p.SourceRequestId.HasValue)
            .Select(p => new RequestSource(p.SourceRequestId!.Value, p.SourceRequestCode!, p.SourceVersion)).Distinct().ToArray();
        if (sources.Length == 0) return cards.All(card => CardStatus(card, proposal, null) == "Completed");
        var ids = sources.Select(s => s.Id).Distinct().ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM public.transport_requests WHERE request_id = ANY({ids}) ORDER BY request_id FOR SHARE", ct);
        var latest = await CurrentPlanSourcesAsync(null, cards, ct);
        return sources.All(source => latest.GetValueOrDefault(source.Id) == source)
            && cards.All(card => CardStatus(card, proposal, null, latest) == "Completed");
    }

    private static AiTimePlan[] RequestPlans(string? linkedPlan, IEnumerable<AiCardResponse> cards) =>
        AiPlanHistory.Read(linkedPlan).Scenarios.Concat(cards.Where(k => k.Status == "Completed" && k.Data.Plan?.SourceType == "Request")
            .Select(k => k.Data.Plan!)).DistinctBy(p => p.Id).OrderBy(p => p.CalculatedAt).TakeLast(12).ToArray();

    private async Task<AiConversationResponse> ApplyPlanOrderAsync(Guid id, Guid cardId, CancellationToken ct)
    {
        var conversation = await OwnedAsync(id, ct);
        RequireIdle(conversation);
        var proposal = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == id, ct);
        var card = await db.Set<AiConversationCard>().AsNoTracking().SingleOrDefaultAsync(c => c.ConversationId == id &&
            c.Id == cardId && c.Kind == "TransportPlan" && c.Status == "Completed", ct);
        if (proposal is not { Status: "Prepared" } || card is null || card.ProposalId != proposal.Id ||
            card.ProposalVersion != proposal.Version || card.Fingerprint != proposal.Fingerprint)
            throw new ConflictException("Phương án không còn khớp đề xuất hiện hành.");
        var plan = AiJson.Read<AiCardPayload>(card.Payload).Plan;
        if (plan?.Plan.Origin is { } origin && AiJson.Write(origin.Context) != AiJson.Write(routeSuggestion.CompanyDepot))
            throw new ConflictException("Nguồn xuất phát đã đổi; cần tính lại phương án trước khi áp dụng thứ tự.");
        if (plan?.SourceType != "Proposal" || plan.SourceVersion != proposal.Version || plan.SourceFingerprint != proposal.Fingerprint ||
            !plan.IsCurrentPolicy ||
            plan.Assessment is not { Route: { Improved: true } order } assessment)
            throw new BadRequestException("Chưa có thứ tự điểm đề xuất để áp dụng.");

        var payload = JsonNode.Parse(proposal.Payload)!.AsObject();
        var stops = payload["stops"]!.AsArray().OfType<JsonObject>().ToDictionary(stop => stop["clientKey"]!.GetValue<Guid>());
        var keys = assessment.Points.ToDictionary(point => point.StopId, point => point.ClientKey);
        var proposalOrder = order.ProposedOrder.Select(stopId => keys.GetValueOrDefault(stopId)).ToArray();
        if (proposalOrder.Length != stops.Count || proposalOrder.Distinct().Count() != stops.Count ||
            proposalOrder.Any(key => key is null || !stops.ContainsKey(key.Value)))
            throw new ConflictException("Thứ tự đề xuất không khớp danh sách điểm.");
        var reordered = new JsonArray(proposalOrder.Select((key, index) =>
        {
            var stop = stops[key!.Value].DeepClone().AsObject();
            stop["sequenceNumber"] = index + 1;
            return (JsonNode)stop;
        }).ToArray());
        payload["stops"] = reordered;
        await SaveProposalAsync(id, AiJson.Read<CreateTransportRequestDraftRequest>(payload.ToJsonString()), proposal.Version, null, ct);
        return await GetAsync(id, ct);
    }

    private async Task<AiTimePlan?> FindReferencedPlanAsync(Guid conversationId, Guid? scenarioId, CancellationToken ct)
    {
        if (scenarioId is null) return null;
        var cards = await db.Set<AiConversationCard>().AsNoTracking().Where(card => card.ConversationId == conversationId &&
            card.Kind == "TransportPlan" && card.Status == "Completed").Select(card => card.Payload).ToArrayAsync(ct);
        return cards.Select(payload => AiJson.Read<AiCardPayload>(payload).Plan)
            .OfType<AiTimePlan>().SingleOrDefault(plan => plan.Id == scenarioId && !plan.Overrides.AreaOnly
                && plan.IsCurrentPolicy)
            ?? throw new ConflictException("Chọn phương án còn hiệu lực của đúng hồ sơ trong cuộc trò chuyện này.");
    }

    private async Task<AiTimePlan> PreviewScenarioAsync(AiConversation c, Guid lease, AiPlanPreviewInput input,
        RequestSource? request, AiTimePlan? reference, CancellationToken ct)
    {
        if (request is not null)
        {
            var requestId = request.Id;
            if (reference is not null && (reference.SourceType != "Request" || reference.SourceRequestId != requestId ||
                reference.SourceVersion != request.Version || reference.SourceRequestCode != request.Code))
                throw new ConflictException("Phương án không còn khớp yêu cầu vận chuyển này.");
            var scenario = (await planner.PreviewAiRequestAsync(requestId, input, area, routeSuggestion, ct, reference)) with
                { SourceRequestCode = request.Code, SourceRequestId = request.Id };
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var current = await LockAsync(c.Id, ct);
                await RequireLeaseAsync(c.Id, lease, ct);
                // Protect the final version check through the short conversation-only commit.
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={requestId} FOR SHARE", ct);
                var latest = await VisibleRequests().Where(r => r.Id == requestId)
                    .Select(r => new RequestSource(r.Id, r.RequestCode, r.RowVersion)).SingleOrDefaultAsync(ct);
                if (latest != request || scenario.SourceVersion != request.Version)
                    throw new ConflictException("Yêu cầu đã thay đổi khi tính; không công bố phương án cũ.");
                if (current.RequestId == requestId)
                {
                    if (current.RequestVersion != request.Version) current.Plan = null;
                    current.RequestVersion = request.Version;
                    current.Plan = AiPlanHistory.Append(current.Plan, scenario);
                }
                await AddCardAsync(c.Id, lease, "TransportPlan", new(Plan: scenario), null, ct);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
            return scenario;
        }
        var proposal = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == c.Id, ct)
            ?? throw new NotFoundException("Chưa có đề xuất để tính.");
        if (reference is not null && (reference.SourceType != "Proposal" || reference.SourceVersion != proposal.Version ||
            reference.SourceFingerprint != proposal.Fingerprint))
            throw new ConflictException("Phương án không còn khớp đề xuất hiện hành.");
        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(proposal.Payload);
        var validation = await ValidateAsync(payload, ct);
        var result = await planner.PreviewAiProposalAsync(payload, locations, proposal.Fingerprint, proposal.Version, input,
            validation.Issues.Where(issue => !issue.Field.EndsWith(".HandlingProvider", StringComparison.Ordinal) && !issue.Field.EndsWith(".ContactName", StringComparison.Ordinal) &&
                !issue.Field.EndsWith(".ContactPhone", StringComparison.Ordinal))
                .Select(i => new PlanningIssue(i.Field, i.Message)).ToArray(), area, routeSuggestion, ct, reference);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(c.Id, ct);
            await RequireLeaseAsync(c.Id, lease, ct);
            var current = await ProposalForUpdateAsync(c.Id, ct);
            if (current is null || current.Version != proposal.Version || current.Fingerprint != proposal.Fingerprint)
                throw new ConflictException("Đề xuất đã đổi trong lúc tính.");
            // A preview only appends a scenario. It never changes the payload, version or approval evidence.
            current.Plan = AiPlanHistory.Append(current.Plan, result);
            await AddCardAsync(c.Id, lease, "TransportPlan", new(Plan: result), current, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
        return result;
    }
}
