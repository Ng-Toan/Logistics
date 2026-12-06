using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    public async Task<AiDraftResult> ConfirmAsync(Guid id, AiConfirmDraft input, CancellationToken ct)
    {
        // Only the authenticated confirmation endpoint creates this capability. Model sessions
        // never receive the captured command/fingerprint or an authority to approve a write.
        Exception? failure = null;
        await using var session = await mcp.OpenAsync(async token => { await OwnedAsync(id, token); },
            async (name, args, token) =>
            {
                try
                {
                    if (name != "create_request_draft" || args.GetProperty("proposalId").GetGuid() != input.ProposalId ||
                        args.GetProperty("version").GetInt64() != input.Version)
                        throw new ConflictException("Tham chiếu xác nhận không khớp.");
                    return AiJson.Element(await ConfirmCoreAsync(id, input, token));
                }
                catch (Exception error) { failure = error; throw; }
            }, ct);
        var output = await session.CallAsync("create_request_draft", AiJson.Element(new { proposalId = input.ProposalId, version = input.Version }), ct);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        if (output.TryGetProperty("error", out _)) throw new ConflictException("Chưa xác định kết quả tạo. Tải lại hội thoại trước khi tiếp tục.");
        return AiJson.Read<AiDraftResult>(output.GetRawText());
    }

    private async Task<AiDraftResult> ConfirmCoreAsync(Guid id, AiConfirmDraft input, CancellationToken ct)
    {
        var c = await OwnedAsync(id, ct);
        if (c.RequestId is not null || input.CommandKey == Guid.Empty) throw new BadRequestException("Xác nhận không hợp lệ.");
        var snapshot = await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == id, ct)
            ?? throw new NotFoundException("Chưa có đề xuất.");
        CheckConfirmation(snapshot, input);
        await RequireConfirmationCardAsync(id, input, snapshot, ct);
        // Replay after a lost response uses a persisted receipt and never calls model or creates again.
        var receipt = await db.Set<AiDraftCommand>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.CommandKey, ct);
        if (receipt is not null) return Replay(receipt, c.AdminId, input);
        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(snapshot.Payload);
        if (snapshot.Status != "Created")
        {
            var validation = await ValidateAsync(payload, ct);
            if (!validation.CanCreateDraft) throw new ValidationException(validation.Issues.GroupBy(i => i.Field)
                .ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray()));
        }
        AiProposal? locked = null;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await ((TransportRequestWriteService)writer).CreateDraftCoordinatedAsync(payload, async token =>
            {
                var conversation = await LockAsync(id, token);
                RequireIdle(conversation);
                // Keep actor eligibility stable through the commit, independently from HTTP/model authorization.
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.accounts WHERE account_id={c.AdminId} FOR SHARE", token);
                await AdminAsync(token);
                var existing = await db.Set<AiDraftCommand>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.CommandKey, token);
                if (existing is not null) throw new AlreadyCreated(Replay(existing, c.AdminId, input));
                locked = await ProposalForUpdateAsync(id, token) ?? throw new NotFoundException("Không tìm thấy đề xuất.");
                CheckConfirmation(locked, input);
                await RequireConfirmationCardAsync(id, input, locked, token);
                if (locked.Status == "Created")
                    throw new AlreadyCreated(new(locked.CreatedRequestId!.Value, locked.CreatedRequestCode!, "DRAFT"));
                // The writer validates this exact immutable payload and locks/rechecks the customer.
                if (locked.Payload != snapshot.Payload) throw new ConflictException("Nội dung đề xuất đã thay đổi.");
            }, async (created, token) =>
            {
                locked!.CreatedRequestId = created.Request.Id; locked.CreatedRequestCode = created.Request.RequestCode;
                locked.Status = "Created"; locked.ConfirmedBy = c.AdminId; locked.ConfirmedAt = clock.GetUtcNow();
                var cards = await db.Set<AiConversationCard>().Where(k => k.ConversationId == id && k.ProposalId == locked.Id &&
                    k.ProposalVersion == locked.Version && k.Fingerprint == locked.Fingerprint && k.Status != "Invalidated").ToArrayAsync(token);
                foreach (var card in cards)
                {
                    card.Status = card.Kind == "DraftConfirmation" ? "Completed" : "Invalidated";
                    if (card.Kind == "DraftConfirmation") card.Result = AiJson.Write(new AiDraftResult(created.Request.Id, created.Request.RequestCode, "DRAFT"));
                    card.UpdatedAt = clock.GetUtcNow();
                }
                db.Add(new AiDraftCommand { Id = input.CommandKey, AdminId = c.AdminId, ProposalId = locked.Id,
                    ProposalVersion = locked.Version, Fingerprint = locked.Fingerprint, RequestId = created.Request.Id,
                    RequestCode = created.Request.RequestCode, CreatedAt = clock.GetUtcNow() });
                db.AuditLogs.Add(new AuditLog { ActorAccountId = c.AdminId, ActorType = AuditActorType.Admin,
                    EntityType = "TRANSPORT_REQUEST", EntityId = created.Request.Id, Action = "AI_REQUEST_DRAFT_CREATED",
                    Description = "Admin xác nhận nội dung đề xuất trợ lý; chỉ tạo NORMAL/DRAFT.",
                    Metadata = System.Text.Json.JsonSerializer.SerializeToDocument(new { source = "AiAssistant", conversationId = id,
                        proposalId = locked.Id, version = locked.Version, fingerprint = locked.Fingerprint, commandKey = input.CommandKey,
                        tool = "create_request_draft", durationMs = timer.ElapsedMilliseconds }),
                    CreatedAt = clock.GetUtcNow() });
                var tracked = db.Set<AiConversation>().Local.Single(x => x.Id == id);
                tracked.Version++; tracked.UpdatedAt = clock.GetUtcNow();
                await Task.CompletedTask;
            }, ct);
            return new(result.Request.Id, result.Request.RequestCode, "DRAFT");
        }
        catch (AlreadyCreated done) { return done.Result; }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        { throw new ConflictException("Command key đã được dùng; tải lại kết quả trước khi thao tác tiếp."); }
    }
    private static void CheckConfirmation(AiProposal p, AiConfirmDraft input)
    {
        if (p.Id != input.ProposalId || p.Version != input.Version || p.Fingerprint != input.Fingerprint ||
            AiJson.Hash(p.Payload) != p.Fingerprint)
            throw new ConflictException("Nội dung/phiên bản đề xuất đã đổi. Xem lại trước khi xác nhận.");
    }
    private static AiDraftResult Replay(AiDraftCommand receipt, long admin, AiConfirmDraft input)
    {
        if (receipt.AdminId != admin || receipt.ProposalId != input.ProposalId || receipt.ProposalVersion != input.Version || receipt.Fingerprint != input.Fingerprint)
            throw new ConflictException("Command key đã dùng cho nội dung khác.");
        return new(receipt.RequestId, receipt.RequestCode, "DRAFT");
    }
    private sealed class AlreadyCreated(AiDraftResult result) : Exception
    {
        public AiDraftResult Result { get; } = result;
    }
}
