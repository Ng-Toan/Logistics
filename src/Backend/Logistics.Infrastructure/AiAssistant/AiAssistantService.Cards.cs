using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    private async Task<AiDraftResult?> DraftReceiptAsync(AiConversation conversation, AiProposal? proposal, CancellationToken ct)
    {
        if (proposal?.Status != "Created" || proposal.CreatedRequestId is not { } requestId) return null;
        return await db.Set<AiDraftCommand>().AsNoTracking().Where(r => r.AdminId == conversation.AdminId &&
            r.ProposalId == proposal.Id && r.ProposalVersion == proposal.Version && r.Fingerprint == proposal.Fingerprint &&
            r.RequestId == requestId && r.RequestCode == proposal.CreatedRequestCode)
            .Select(r => new AiDraftResult(r.RequestId, r.RequestCode, "DRAFT")).FirstOrDefaultAsync(ct);
    }

    private async Task<JsonElement> PresentDraftAsync(AiConversation conversation, JsonElement args, CancellationToken ct)
    {
        var proposal = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == conversation.Id, ct);
        if (proposal is null) return AiJson.Element(new { error = "ProposalNotPrepared" });
        var cardId = args.GetProperty("cardId").GetGuid();
        if (proposal.Id != args.GetProperty("proposalId").GetGuid() || proposal.Version != args.GetProperty("version").GetInt64() ||
            proposal.Fingerprint != args.GetProperty("fingerprint").GetString())
            return AiJson.Element(new { error = "ProposalReferenceChanged", guidance = "Dùng tham chiếu hiện hành từ backend." });
        var card = await db.Set<AiConversationCard>().AsNoTracking().SingleOrDefaultAsync(k => k.Id == cardId &&
            k.ConversationId == conversation.Id && k.Kind == "DraftConfirmation" && k.ProposalId == proposal.Id &&
            k.ProposalVersion == proposal.Version && k.Fingerprint == proposal.Fingerprint, ct);
        if (card is null || card.Status == "Invalidated")
            return AiJson.Element(new { error = "DraftCardUnavailable", guidance = "Thẻ này đã hết hiệu lực hoặc không tồn tại." });
        if (args.GetProperty("kind").GetString() == "Receipt")
        {
            var receipt = card.Status == "Completed" ? await DraftReceiptAsync(conversation, proposal, ct) : null;
            return receipt is null ? AiJson.Element(new { error = "DraftReceiptUnavailable" })
                : AiJson.Element(new { draftAction = new AiVerifiedDraftAction("Receipt", proposal.Id, proposal.Version, proposal.Fingerprint, card.Id, receipt) });
        }
        if (card.Status == "Deferred") return AiJson.Element(new { error = "ConfirmationDeferred", guidance = "Admin có thể xem lại đề xuất đã để sau." });
        if (proposal.Status != "Prepared" || card.Status != "Pending") return AiJson.Element(new { error = "DraftCardUnavailable" });
        var cards = await DraftCardsAsync(conversation.Id, proposal.Id, proposal.Version, proposal.Fingerprint, ct);
        var state = DraftInteraction(cards, AiJson.Read<AiProposalValidation>(proposal.Validation).CanCreateDraft) ?? "NeedsInformation";
        return AiJson.Element(new { draftAction = new AiVerifiedDraftAction(state, proposal.Id, proposal.Version, proposal.Fingerprint, card.Id) });
    }

    private async Task AddCardAsync(Guid conversation, Guid? turn, string kind, AiCardPayload payload,
        AiProposal? proposal, CancellationToken ct)
    {
        var position = await db.Set<AiConversationCard>().Where(k => k.ConversationId == conversation).MaxAsync(k => (int?)k.Position, ct) ?? 0;
        position = Math.Max(position, db.Set<AiConversationCard>().Local.Where(k => k.ConversationId == conversation).Select(k => k.Position).DefaultIfEmpty().Max());
        var sequence = turn.HasValue ? await db.Set<AiTurn>().Where(t => t.Id == turn).Select(t => t.Sequence).SingleAsync(ct)
            : await db.Set<AiTurn>().Where(t => t.ConversationId == conversation).MaxAsync(t => (int?)t.Sequence, ct) ?? 0;
        db.Add(new AiConversationCard { Id = Guid.NewGuid(), ConversationId = conversation, TurnId = turn,
            AfterTurnSequence = sequence, Position = position + 1, Kind = kind, Payload = AiJson.Write(payload),
            Status = kind == "TransportPlan" ? "Completed" : "Pending", ProposalId = proposal?.Id,
            ProposalVersion = proposal?.Version, Fingerprint = proposal?.Fingerprint, CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow() });
    }
    private async Task InvalidateProposalCardsAsync(Guid conversation, CancellationToken ct)
    {
        var cards = await db.Set<AiConversationCard>().Where(k => k.ConversationId == conversation &&
            k.ProposalId != null && k.Status != "Invalidated").ToArrayAsync(ct);
        foreach (var card in cards) { card.Status = "Invalidated"; card.UpdatedAt = clock.GetUtcNow(); }
    }
    private async Task AddProposalCardsAsync(AiConversation c, AiProposal p, Guid? turn, CancellationToken ct)
    {
        await InvalidateProposalCardsAsync(c.Id, ct);
        var snapshot = Response(p)!;
        await AddCardAsync(c.Id, turn, "DraftConfirmation", new(Proposal: snapshot), p, ct);
        foreach (var stop in snapshot.Payload.Stops.Where(s => s.ClientKey != Guid.Empty && string.IsNullOrEmpty(s.LocationConfirmationToken)))
            await AddCardAsync(c.Id, turn, "LocationConfirmation", new(StopKey: stop.ClientKey, Stop: stop), p, ct);
    }
    private static string CardStatus(AiConversationCard card, AiProposal? proposal, long? requestVersion,
        IReadOnlyDictionary<long, RequestSource>? sources = null)
    {
        // A confirmation belongs to its point, not to the versions of unrelated points/lots.
        // This also presents an accepted confirmation from older duplicated card sets correctly.
        if (card.Kind == "LocationConfirmation" && card.Result is not null && proposal is not null && proposal.Id == card.ProposalId)
        {
            var saved = AiJson.Read<AiCardPayload>(card.Payload).Stop;
            var current = AiJson.Read<CreateTransportRequestDraftRequest>(proposal.Payload).Stops
                .SingleOrDefault(s => s.ClientKey == saved?.ClientKey);
            if (saved is not null && current is not null && !string.IsNullOrEmpty(saved.LocationConfirmationToken)
                && saved.LocationConfirmationToken == current.LocationConfirmationToken && SameLocation(saved, current))
                return "Completed";
        }
        if (card.Status == "Invalidated") return card.Status;
        if (card.ProposalId.HasValue && (proposal is null || proposal.Id != card.ProposalId || proposal.Version != card.ProposalVersion || proposal.Fingerprint != card.Fingerprint))
            return "Invalidated";
        if (card.Kind == "CustomerChoice" && proposal?.Status == "Created" &&
            AiJson.Read<AiCardPayload>(card.Payload).Purpose == "Draft") return "Invalidated";
        if (card.Kind == "DraftConfirmation" && proposal?.Status == "Created") return "Completed";
        if (card.Kind == "LocationConfirmation" && proposal?.Status == "Created") return "Invalidated";
        var plan = AiJson.Read<AiCardPayload>(card.Payload).Plan;
        if (plan is not null && !plan.IsCurrentPolicy) return "Invalidated";
        if (plan?.SourceType == "Request")
        {
            var version = requestVersion;
            if (plan.SourceRequestId is { } id)
            {
                var source = sources?.GetValueOrDefault(id);
                if (source?.Code != plan.SourceRequestCode) return "Invalidated";
                version = source?.Version;
            }
            if (plan.SourceVersion != version) return "Invalidated";
        }
        if (plan?.SourceType == "Proposal" && (proposal is null || plan.SourceVersion != proposal.Version || plan.SourceFingerprint != proposal.Fingerprint)) return "Invalidated";
        return card.Status;
    }
    private static bool SameLocation(RequestStopInput a, RequestStopInput b) =>
        a.ClientKey == b.ClientKey && a.StopType == b.StopType && a.SequenceNumber == b.SequenceNumber
        && a.Address == b.Address && a.Latitude == b.Latitude && a.Longitude == b.Longitude;

    private async Task RefreshConfirmedLocationCardsAsync(AiConversation conversation, AiProposal proposal, CancellationToken ct)
    {
        var snapshot = Response(proposal)!;
        var cards = await db.Set<AiConversationCard>().Where(k => k.ConversationId == conversation.Id
            && k.ProposalId == proposal.Id && k.Status != "Invalidated").ToArrayAsync(ct);
        foreach (var card in cards)
        {
            if (card.Kind == "TransportPlan") { card.Status = "Invalidated"; card.UpdatedAt = clock.GetUtcNow(); continue; }
            if (card.Kind == "DraftConfirmation" && card.Status is "Pending" or "Deferred")
                card.Payload = AiJson.Write(new AiCardPayload(Proposal: snapshot));
            else if (card.Kind == "LocationConfirmation" && card.Status == "Pending")
            {
                var key = AiJson.Read<AiCardPayload>(card.Payload).StopKey;
                var stop = snapshot.Payload.Stops.SingleOrDefault(s => s.ClientKey == key);
                if (stop is null) { card.Status = "Invalidated"; continue; }
                card.Payload = AiJson.Write(new AiCardPayload(StopKey: key, Stop: stop));
            }
            else continue;
            card.ProposalVersion = proposal.Version; card.Fingerprint = proposal.Fingerprint;
            card.UpdatedAt = clock.GetUtcNow();
        }
    }
    private static AiCardResponse CardResponse(AiConversationCard card, AiProposal? proposal, long? requestVersion,
        IReadOnlyDictionary<long, RequestSource> sources, AiDraftResult? receipt = null)
    {
        var status = CardStatus(card, proposal, requestVersion, sources);
        var result = card.Kind == "DraftConfirmation" && status == "Completed" ? receipt : null;
        if (card.Kind == "DraftConfirmation" && status == "Completed" && result is null) status = "Invalidated";
        var payload = AiJson.Read<AiCardPayload>(card.Payload);
        if (card.Kind == "LocationConfirmation" && status == "Completed" && proposal is not null)
            payload = payload with { Stop = AiJson.Read<CreateTransportRequestDraftRequest>(proposal.Payload).Stops
                .Single(s => s.ClientKey == payload.StopKey) };
        if (payload.Proposal is { } old) payload = payload with { Proposal = old with { Validation = PresentValidation(old.Validation) } };
        return new(card.Id, card.AfterTurnSequence, card.Position, card.Kind, status, card.ProposalId,
            card.ProposalVersion, card.Fingerprint, payload, result, card.CreatedAt,
            card.Kind == "CustomerChoice" && card.Result is not null ? AiJson.Read<AiCustomerOption>(card.Result).Id : null);
    }
    private async Task RequireConfirmationCardAsync(Guid conversation, AiConfirmDraft input, AiProposal proposal, CancellationToken ct)
    {
        if (input.CardId is not { } id) return; // Older trusted clients keep the exact proposal confirmation contract.
        var card = await db.Set<AiConversationCard>().AsNoTracking().SingleOrDefaultAsync(k => k.Id == id && k.ConversationId == conversation, ct);
        if (card is null || card.Kind != "DraftConfirmation" || card.ProposalId != input.ProposalId ||
            card.ProposalVersion != input.Version || card.Fingerprint != input.Fingerprint ||
            CardStatus(card, proposal, null) is not ("Pending" or "Completed"))
            throw new ConflictException("Thẻ xác nhận đã hoãn hoặc hết hiệu lực. Xem lại bản hiện hành.");
    }
    public async Task<AiConversationResponse> ActOnCardAsync(Guid id, Guid cardId, AiCardAction input, CancellationToken ct)
    {
        if (input.CommandKey == Guid.Empty || input.Action is not ("SelectCustomer" or "ConfirmLocation" or "Defer" or "Resume" or "ApplyPlanOrder"))
            throw new BadRequestException("Thao tác thẻ không hợp lệ.");
        if (input.Action == "ApplyPlanOrder")
            return await ApplyPlanOrderAsync(id, cardId, ct);
        string? continuation = null;
        var draftContinuation = false;
        string actionSource = "Action"; Guid? parentTurn = null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AiJson.Write(new { input.Action, input.CustomerId, input.Location }))));
        long version;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var c = await LockAsync(id, ct); RequireIdle(c);
            var card = await db.Set<AiConversationCard>().SingleOrDefaultAsync(k => k.Id == cardId && k.ConversationId == id, ct)
                ?? throw new NotFoundException("Không tìm thấy thẻ trong hội thoại.");
            var proposal = await ProposalForUpdateAsync(id, ct);
            parentTurn = card.TurnId;
            draftContinuation = card.Kind == "CustomerChoice" && AiJson.Read<AiCardPayload>(card.Payload).Purpose != "Lookup";
            if (card.ActionKey == input.CommandKey)
            {
                if (card.ActionHash != hash) throw new ConflictException("Khóa thao tác đã dùng cho nội dung khác.");
                continuation = ActionContinuation(card);
                var cardGoal = AiJson.Read<AiCardPayload>(card.Payload).Purpose;
                if (card.Kind == "CustomerChoice" && card.Result is not null && AiJson.Read<AiCustomerOption>(card.Result).Id !=
                    (cardGoal == "Lookup" ? AiWorkflow.Read(c.Workflow).ViewedCustomerId : c.SelectedCustomerId))
                    continuation = null;
                if (card.Kind == "LocationConfirmation" && proposal is not null)
                {
                    var key = AiJson.Read<AiCardPayload>(card.Payload).StopKey;
                    if (AiJson.Read<CreateTransportRequestDraftRequest>(proposal.Payload).Stops.All(s => s.ClientKey != key || string.IsNullOrEmpty(s.LocationConfirmationToken)))
                        continuation = null;
                }
            }
            else
            {
                var state = CardStatus(card, proposal, c.RequestVersion);
                if (state == "Invalidated" || state == "Completed") throw new ConflictException("Thẻ đã được xử lý hoặc hết hiệu lực. Tải lại hội thoại.");
                var data = AiJson.Read<AiCardPayload>(card.Payload);
                if (input.Action is "Defer" or "Resume")
                {
                    if (card.Kind != "DraftConfirmation" || (input.Action == "Resume" && state != "Deferred")) throw new BadRequestException("Thẻ không hỗ trợ thao tác này.");
                    card.Status = input.Action == "Defer" ? "Deferred" : "Pending";
                }
                else if (input.Action == "SelectCustomer")
                {
                    if ((c.RequestId is not null && data.Purpose != "Lookup") || card.Kind != "CustomerChoice" || state != "Pending" || input.CustomerId is not { } customerId ||
                        data.Customers?.Any(x => x.Id == customerId) != true) throw new BadRequestException("Khách không thuộc các lựa chọn của thẻ.");
                    var workflow = AiWorkflow.Read(c.Workflow);
                    if (data.Purpose == "Draft")
                    {
                        if (card.ProposalVersion != proposal?.Version)
                            throw new ConflictException("Đề xuất đã đổi kể từ khi thẻ chọn khách được tạo.");
                        await customers.EnsureEligibleForRequestAsync(customerId, ct);
                    }
                    var customer = await db.Customers.AsNoTracking().Where(x => x.Id == customerId)
                        .Select(x => new AiCustomerOption(x.Id, x.CustomerCode, x.CustomerName, x.Type.ToString(), x.IsActive && x.EmailVerifiedAt != null)).SingleOrDefaultAsync(ct)
                        ?? throw new NotFoundException("Khách không còn tồn tại.");
                    if (data.Purpose == "Lookup")
                        c.Workflow = AiJson.Write(workflow with { ViewedCustomerId = customerId });
                    else
                        c.SelectedCustomerId = customerId;
                    card.Result = AiJson.Write(customer);
                    if (data.Purpose == "Draft" && proposal is { Status: "Prepared" })
                    {
                        var node = JsonNode.Parse(proposal.Payload)!; node["customerId"] = customerId;
                        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());
                        if (ApplyProposal(proposal, payload, await ValidateAsync(payload, ct))) await AddProposalCardsAsync(c, proposal, null, ct);
                    }
                    card.Status = "Completed";
                    if (card.ProposalId.HasValue && proposal is not null)
                    {
                        card.ProposalVersion = proposal.Version;
                        card.Fingerprint = proposal.Fingerprint;
                    }
                    // Existing proposal cards already show the result; no model paraphrase is needed.
                    continuation = data.Purpose == "Lookup" || proposal is null ? ActionContinuation(card) : null;
                    card.Payload = AiJson.Write(data with { ResumeModel = continuation is not null });
                }
                else
                {
                    if (c.RequestId is not null || card.Kind != "LocationConfirmation" || state != "Pending" || proposal is not { Status: "Prepared" } ||
                        input.Location is not { } location || data.StopKey != location.ClientKey) throw new BadRequestException("Vị trí không khớp thẻ.");
                    var node = JsonNode.Parse(proposal.Payload)!;
                    var stop = node["stops"]!.AsArray().OfType<JsonObject>().SingleOrDefault(s => s["clientKey"]!.GetValue<Guid>() == location.ClientKey)
                        ?? throw new ConflictException("Điểm đã thay đổi.");
                    stop["address"] = location.Address; stop["latitude"] = location.Latitude; stop["longitude"] = location.Longitude;
                    stop["locationConfirmationToken"] = location.ConfirmationToken;
                    var payload = AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());
                    locations.Validate(payload.Stops.Single(s => s.ClientKey == location.ClientKey));
                    ApplyProposal(proposal, payload, await ValidateAsync(payload, ct));
                    card.Status = "Completed"; card.Result = AiJson.Write(new { location.ClientKey });
                    card.ProposalVersion = proposal.Version; card.Fingerprint = proposal.Fingerprint;
                    card.Payload = AiJson.Write(new AiCardPayload(StopKey: location.ClientKey, Stop: payload.Stops.Single(s => s.ClientKey == location.ClientKey)));
                    await RefreshConfirmedLocationCardsAsync(c, proposal, ct);
                    continuation = null; // Map validation and refreshed cards are sufficient feedback.
                }
                card.ActionKey = input.CommandKey; card.ActionHash = hash; card.UpdatedAt = clock.GetUtcNow();
                if (card.TurnId is { } originId)
                {
                    var origin = await db.Set<AiTurn>().SingleOrDefaultAsync(t => t.Id == originId && t.Status == "Waiting", ct);
                    if (origin is not null)
                    {
                        origin.Status = "Completed";
                        // The completed customer card now shows the selection. Retire its instruction to choose.
                        if (card.Kind == "CustomerChoice") origin.Answer = null;
                        var trace = AiJson.Read<List<Logistics.Application.AiAssistant.AiInvocation>>(origin.Invocations);
                        trace.Add(new("Interaction", input.Action, "Completed", 0, TurnId: originId, Code: "ActionApplied",
                            Source: "Action", ActionId: input.CommandKey, ParentTurnId: originId));
                        origin.Invocations = AiJson.Write(trace);
                    }
                }
                c.Version++; c.UpdatedAt = clock.GetUtcNow();
                await db.SaveChangesAsync(ct);
            }
            version = c.Version;
            await tx.CommitAsync(ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
        if (continuation is not null && Config.Ready)
        {
            // Stable message identity makes an action replay continue at most one model turn.
            actionSource = "Action:" + input.Action;
            return await RunChatAsync(id, new(input.CommandKey, version, continuation), actionSource, input.CommandKey, parentTurn, ct, draftContinuation);
        }
        return await GetAsync(id, ct);
    }
    private static string? ActionContinuation(AiConversationCard card) => card.Kind switch
    {
        "CustomerChoice" when card.Status == "Completed" && card.Result is not null && AiJson.Read<AiCardPayload>(card.Payload).ResumeModel != false =>
            AiJson.Read<AiCardPayload>(card.Payload).Purpose == "Lookup" ?
            "Tôi đã làm rõ khách cần tra cứu là " + AiJson.Read<AiCustomerOption>(card.Result).Code + ". Chỉ trả thông tin khách, không soạn yêu cầu." :
            "Tôi đã chọn khách hàng " + AiJson.Read<AiCustomerOption>(card.Result).Code + " cho đề xuất. Hãy tiếp tục soạn với lựa chọn này.",
        _ => null
    };
    private static bool ApplyProposal(AiProposal p, CreateTransportRequestDraftRequest payload, AiProposalValidation validation)
    {
        if (p.Version > 0 && p.Fingerprint == AiJson.Hash(AiJson.Write(payload)) &&
            AiJson.Write(AiJson.Read<AiProposalValidation>(p.Validation)) == AiJson.Write(validation)) return false;
        p.Version++; p.Payload = AiJson.Write(payload); p.Fingerprint = AiJson.Hash(p.Payload); p.Validation = AiJson.Write(validation);
        p.Plan = null; p.ConfirmedAt = null; p.ConfirmedBy = null;
        return true;
    }
}
