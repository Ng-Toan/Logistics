using System.Text.Json;
using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    private async Task<AiVerifiedDraftAction?> ReadRetryDraftAsync(Guid conversation, Guid? parent, CancellationToken ct)
    {
        if (parent is null) return null;
        var turn = await db.Set<AiTurn>().AsNoTracking().SingleAsync(t => t.Id == parent && t.ConversationId == conversation, ct);
        var action = AiJson.Read<List<AiInvocation>>(turn.Invocations).LastOrDefault(i =>
            i.Kind == "Tool" && i.Outcome == "Completed" && i.DraftAction is not null)?.DraftAction;
        if (action is null || action.State is not ("AwaitingLocation" or "AwaitingConfirmation" or "NeedsInformation")) return null;
        var proposal = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == conversation, ct);
        var card = await db.Set<AiConversationCard>().AsNoTracking().SingleOrDefaultAsync(k => k.Id == action.CardId && k.ConversationId == conversation, ct);
        return proposal is { Status: "Prepared" } && card is not null && card.ProposalId == action.ProposalId &&
            card.ProposalVersion == action.Version && card.Fingerprint == action.Fingerprint && CardStatus(card, proposal, null) == "Pending"
            ? action : null;
    }
    private static AiInvocation? RetryTrace(AiTurn turn)
    {
        try { return AiJson.Read<List<AiInvocation>>(turn.Invocations).FirstOrDefault(i => i.Kind == "TurnStart"); }
        catch (JsonException) { throw new ConflictException("Lượt trước thiếu căn cứ xử lý; cần đọc lại hội thoại."); }
    }

    // Caller holds the owned conversation lock. Retry intent comes from persisted server
    // actions, never from a model flag or matching a phrase in a newly submitted message.
    private async Task<(Guid? ActionId, bool DraftContinuation)> ResolveRetryAsync(AiConversation c, AiChatInput input, CancellationToken ct)
    {
        var previous = await db.Set<AiTurn>().AsNoTracking().SingleOrDefaultAsync(t =>
            t.ConversationId == c.Id && t.Id == input.RetryOfTurnId, ct)
            ?? throw new NotFoundException("Không tìm thấy lượt cần thử lại trong hội thoại này.");
        if (previous.Status is not ("Failed" or "Interrupted") || previous.UserText != input.Text)
            throw new ConflictException("Chỉ thử lại đúng nội dung của lượt đã lỗi hoặc gián đoạn.");
        if (await db.Set<AiTurn>().AnyAsync(t => t.ConversationId == c.Id && t.Sequence > previous.Sequence &&
            (t.UserText != input.Text || (t.Status != "Failed" && t.Status != "Interrupted")), ct))
            throw new ConflictException("Hội thoại đã có nội dung mới. Không chạy lại thao tác cũ.");
        var trace = RetryTrace(previous);
        // Compatibility with earlier WPF versions that retried an action as a plain Message.
        // Inherit only through an uninterrupted chain of identical failed retries with a
        // real server action at its root, then recheck that action's selected customer below.
        if (trace?.Source == "Message" && trace.ActionId is null)
        {
            var earlier = await db.Set<AiTurn>().AsNoTracking().Where(t => t.ConversationId == c.Id &&
                t.Sequence < previous.Sequence && t.UserText == input.Text && (t.Status == "Failed" || t.Status == "Interrupted"))
                .OrderByDescending(t => t.Sequence).ToArrayAsync(ct);
            foreach (var candidate in earlier)
            {
                var root = RetryTrace(candidate);
                if (root?.Source != "Action:SelectCustomer" || root.ActionId is null) continue;
                if (!await db.Set<AiTurn>().AnyAsync(t => t.ConversationId == c.Id && t.Sequence > candidate.Sequence &&
                    t.Sequence <= previous.Sequence && (t.UserText != input.Text || (t.Status != "Failed" && t.Status != "Interrupted")), ct))
                    trace = root;
                break;
            }
        }
        if (trace?.ActionId is not { } action) return (null, false);
        if (trace.Source is not ("Action:SelectCustomer" or "Retry"))
            throw new ConflictException("Không hỗ trợ thử lại thao tác này bằng tin nhắn.");
        var card = await db.Set<AiConversationCard>().AsNoTracking().SingleOrDefaultAsync(k =>
            k.ConversationId == c.Id && k.ActionKey == action && k.Kind == "CustomerChoice" && k.Status == "Completed", ct)
            ?? throw new ConflictException("Thao tác chọn khách không còn hiệu lực.");
        if (card.Result is null || ActionContinuation(card) != input.Text)
            throw new ConflictException("Lượt thử lại không khớp thao tác đã xác nhận.");
        var data = AiJson.Read<AiCardPayload>(card.Payload);
        var selected = AiJson.Read<AiCustomerOption>(card.Result).Id;
        var draft = data.Purpose == "Draft";
        if (selected != (draft ? c.SelectedCustomerId : AiWorkflow.Read(c.Workflow).ViewedCustomerId))
            throw new ConflictException("Khách đã thay đổi; không dùng lại lựa chọn cũ.");
        if (draft)
        {
            if (c.RequestId.HasValue || await db.Set<AiProposal>().AnyAsync(p => p.ConversationId == c.Id && p.Status == "Created", ct))
                throw new ConflictException("Đề xuất đã tạo yêu cầu hoặc hội thoại chỉ đọc; không chạy lại bước soạn.");
            await customers.EnsureEligibleForRequestAsync(selected, ct);
        }
        return (action, draft);
    }
}
