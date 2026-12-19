using System.ComponentModel.DataAnnotations;
using System.Data;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Quotations;

public sealed class QuotationPublicReplyService(LogisticsDbContext db, TimeProvider clock) : IQuotationPublicReplyService
{
    public async Task<QuotationPublicPage?> ReadAsync(string token, CancellationToken ct)
    {
        var hash = QuotationReplyToken.Hash(token);
        if (hash is null) return null;
        var capability = await Tokens(hash).SingleOrDefaultAsync(ct);
        if (capability is null) return null;
        var quote = await db.Quotations.AsNoTracking().SingleOrDefaultAsync(q => q.Id == capability.RelatedEntityId, ct);
        if (quote is null || quote.Status == QuotationStatus.Draft) return null;
        var previous = await db.QuotationResponses.AsNoTracking().SingleOrDefaultAsync(r => r.QuotationId == quote.Id, ct);
        var newer = await NewerPublished(quote, ct);
        var accepted = await AnotherAccepted(quote, ct);
        var allowed = QuotationReplyRules.Evaluate(quote, capability, previous, CustomerResponseType.Accepted, newer, accepted, clock.GetUtcNow())
            == QuotationReplyPermission.Record;
        if (await db.TransportRequests.AsNoTracking().AnyAsync(r => r.Id == quote.RequestId && r.DeletedAt != null, ct)) allowed = false;
        var storedLines = await db.QuotationChargeItems.AsNoTracking().Where(i => i.QuotationId == quote.Id)
            .OrderBy(i => i.SequenceNumber).ToArrayAsync(ct);
        var moneyValid = QuotationStoredMoney.IsValid(quote, storedLines);
        allowed &= moneyValid;
        var lines = storedLines.Select(i => new QuotationPublicLine(i.Description, i.Quantity, i.UnitPrice, i.Amount)).ToArray();
        var context = await db.TransportRequests.AsNoTracking().Where(r => r.Id == quote.RequestId)
            .Select(r => new { r.RequestCode, r.Customer.CustomerName }).SingleOrDefaultAsync(ct);
        return new(quote.QuotationNumber, quote.VersionNumber, quote.ValidUntil, quote.TotalAmount, lines, allowed,
            previous is not null ? "Báo giá đã có phản hồi cuối." : !moneyValid ? "Báo giá cũ cần đối soát quy tắc tiền; chưa thể ghi nhận phản hồi mới." : allowed ? "Mở trang chỉ để xem. Chọn xác nhận để gửi phản hồi."
                : "Báo giá hết hạn, đã bị thay thế hoặc không còn cho phép phản hồi.")
            { CustomerName = context?.CustomerName, RequestCode = context?.RequestCode, Branding = QuotationReadService.ReadBranding(quote.DocumentBrandingJson),
                Route = QuotationPricingService.ReadBasis(quote.RoutePriceBasisJson) };
    }

    public async Task<QuotationPublicReplyResult> ReplyAsync(string token, QuotationReplyRequest input, CancellationToken ct)
    {
        try { return await ReplyCoreAsync(token,input,ct); }
        catch(Exception error) when(QuotationCommandRunner.IsConcurrencyFailure(error))
        { return QuotationPublicReplyResult.Conflict; }
    }

    private async Task<QuotationPublicReplyResult> ReplyCoreAsync(string token, QuotationReplyRequest input, CancellationToken ct)
    {
        var hash = QuotationReplyToken.Hash(token);
        if (hash is null || !Validator.TryValidateObject(input, new(input), [], true))
            return QuotationPublicReplyResult.Unavailable;
        var decision = input.Decision switch
        {
            "ACCEPTED" => CustomerResponseType.Accepted,
            "REJECTED" => CustomerResponseType.Rejected,
            _ => CustomerResponseType.RevisionRequested
        };
        // Only discover immutable IDs before acquiring locks; never use this snapshot for a decision.
        var capability = await Tokens(hash).SingleOrDefaultAsync(ct);
        if (capability is null) return QuotationPublicReplyResult.Unavailable;
        var requestId = await db.Quotations.AsNoTracking().Where(q => q.Id == capability.RelatedEntityId)
            .Select(q => (long?)q.RequestId).SingleOrDefaultAsync(ct);
        if (!requestId.HasValue) return QuotationPublicReplyResult.Unavailable;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", ct);
        // Shared order with the publisher: Request -> Quotation -> Token.
        var request = await db.TransportRequests.FromSqlInterpolated(
            $"SELECT * FROM public.transport_requests WHERE request_id={requestId.Value} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (request is null) return QuotationPublicReplyResult.Unavailable;
        var quote = await db.Quotations.FromSqlInterpolated(
            $"SELECT * FROM public.quotations WHERE quotation_id={capability.RelatedEntityId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        var lockedToken = await db.EmailActionTokens.FromSqlInterpolated(
            $"SELECT * FROM public.email_action_tokens WHERE email_action_token_id={capability.Id} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (quote is null || quote.RequestId != request.Id || lockedToken is null || lockedToken.TokenHash != hash
            || lockedToken.Scope != EmailActionScope.Quotation || lockedToken.RelatedEntityId != quote.Id
            || lockedToken.EmailDeliveryLogId != capability.EmailDeliveryLogId
            || lockedToken.RecipientEmail != capability.RecipientEmail)
            return QuotationPublicReplyResult.Unavailable;
        var previous = await db.QuotationResponses.AsNoTracking().SingleOrDefaultAsync(r => r.QuotationId == quote.Id, ct);
        var now = clock.GetUtcNow();
        var permission = QuotationReplyRules.Evaluate(quote, lockedToken, previous, decision,
            await NewerPublished(quote, ct), await AnotherAccepted(quote, ct), now);
        if (permission == QuotationReplyPermission.Record && request.DeletedAt.HasValue)
            return QuotationPublicReplyResult.Unavailable;
        if (permission != QuotationReplyPermission.Record)
            return permission switch
            {
                QuotationReplyPermission.Replay => QuotationPublicReplyResult.Replayed,
                QuotationReplyPermission.Conflict => QuotationPublicReplyResult.Conflict,
                _ => QuotationPublicReplyResult.Unavailable
            };
        if (!QuotationStoredMoney.IsValid(quote, await db.QuotationChargeItems.AsNoTracking().Where(l => l.QuotationId == quote.Id).ToArrayAsync(ct)))
            return QuotationPublicReplyResult.Unavailable;
        try
        {
            // No client email/account or idempotency cache involved. Durable response owns replay.
            db.QuotationResponses.Add(new QuotationResponse
            {
                QuotationId = quote.Id, ResponseType = decision, CustomerComment = input.Comment,
                RespondedEmail = lockedToken.RecipientEmail, RespondedAt = now
            });
            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.quotations SET status={input.Decision} WHERE quotation_id={quote.Id}
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.email_action_tokens SET used_at={now}, selected_action={input.Decision}
                WHERE email_action_token_id={lockedToken.Id}
                """, ct);
            await tx.CommitAsync(ct);
            return QuotationPublicReplyResult.Recorded;
        }
        catch (Npgsql.PostgresException e) when (e.SqlState == "P1273")
        {
            // Database clock can cross expiry after the app-side check. Disposal rolls back all writes.
            return QuotationPublicReplyResult.Unavailable;
        }
    }

    private IQueryable<EmailActionToken> Tokens(string hash) => db.EmailActionTokens.AsNoTracking()
        .Where(t => t.TokenHash == hash && t.Scope == EmailActionScope.Quotation
            && t.EmailDeliveryLog.EmailType == EmailType.Quotation
            && t.EmailDeliveryLog.RelatedEntityId == t.RelatedEntityId
            && t.EmailDeliveryLog.RecipientEmail == t.RecipientEmail);
    private Task<bool> NewerPublished(Quotation quote, CancellationToken ct) => db.Quotations.AsNoTracking()
        .AnyAsync(q => q.RequestId == quote.RequestId && q.VersionNumber > quote.VersionNumber && q.Status != QuotationStatus.Draft, ct);
    private Task<bool> AnotherAccepted(Quotation quote, CancellationToken ct) => db.Quotations.AsNoTracking()
        .AnyAsync(q => q.RequestId == quote.RequestId && q.Id != quote.Id && q.Status == QuotationStatus.Accepted, ct);
}
