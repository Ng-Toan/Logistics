using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Trips;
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

    private async Task<bool> TurnPlanSourcesAreCurrentAsync(Guid conversation, Guid turn, CancellationToken ct)
    {
        var cards = await db.Set<AiConversationCard>().AsNoTracking().Where(k => k.ConversationId == conversation && k.TurnId == turn &&
            k.Kind == "TransportPlan").ToArrayAsync(ct);
        var sources = RequestCardPlans(cards).Where(p => p.SourceRequestId.HasValue)
            .Select(p => new RequestSource(p.SourceRequestId!.Value, p.SourceRequestCode!, p.SourceVersion)).Distinct().ToArray();
        if (sources.Length == 0) return true;
        var ids = sources.Select(s => s.Id).Distinct().ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM public.transport_requests WHERE request_id = ANY({ids}) ORDER BY request_id FOR SHARE", ct);
        var latest = await CurrentPlanSourcesAsync(null, cards, ct);
        return sources.All(source => latest.GetValueOrDefault(source.Id) == source);
    }

    private static AiTimePlan[] RequestPlans(string? linkedPlan, IEnumerable<AiCardResponse> cards) =>
        AiPlanHistory.Read(linkedPlan).Scenarios.Concat(cards.Where(k => k.Status == "Completed" && k.Data.Plan?.SourceType == "Request")
            .Select(k => k.Data.Plan!)).DistinctBy(p => p.Id).OrderBy(p => p.CalculatedAt).TakeLast(12).ToArray();

    private async Task<AiTimePlan> PreviewScenarioAsync(AiConversation c, Guid lease, AiPlanPreviewInput input, RequestSource? request, CancellationToken ct)
    {
        var planner = new TripPlanningService(db, routing, clock);
        if (request is not null)
        {
            var requestId = request.Id;
            var scenario = (await planner.PreviewAiRequestAsync(requestId, input, ct)) with
                { SourceRequestCode = request.Code, SourceRequestId = request.Id };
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
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
            return scenario;
        }
        var proposal = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == c.Id, ct)
            ?? throw new NotFoundException("Chưa có đề xuất để tính.");
        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(proposal.Payload);
        var validation = await ValidateAsync(payload, ct);
        var result = await planner.PreviewAiProposalAsync(payload, locations, proposal.Fingerprint, proposal.Version, input,
            validation.CanCreateDraft ? [] : validation.Issues.Select(i => new PlanningIssue(i.Field, i.Message)).ToArray(), ct);
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(c.Id, ct); await RequireLeaseAsync(c.Id, lease, ct);
            var current = await ProposalForUpdateAsync(c.Id, ct);
            if (current is null || current.Version != proposal.Version || current.Fingerprint != proposal.Fingerprint)
                throw new ConflictException("Đề xuất đã đổi trong lúc tính.");
            // A preview only appends a scenario. It never changes the payload, version or approval evidence.
            current.Plan = AiPlanHistory.Append(current.Plan, result);
            await AddCardAsync(c.Id, lease, "TransportPlan", new(Plan: result), current, ct);
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        }
        return result;
    }
}
