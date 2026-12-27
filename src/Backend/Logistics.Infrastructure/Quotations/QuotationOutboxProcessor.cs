using System.Data;
using System.Text.Json;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Quotations;

public sealed class QuotationOutboxProcessor(LogisticsDbContext db, IQuotationPayloadProtector protector,
    IEmailSender sender, IOptions<QuotationDeliveryOptions> options, TimeProvider clock)
{
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var config = options.Value;
        if (!config.Enabled) return false;
        if (!config.IsValid) throw new QuotationDeliveryUnavailableException("QuotationDelivery chưa cấu hình hợp lệ; worker không gửi email.");
        protector.EnsureReady(); // Configuration failure must not expire, claim or consume a job.
        await ExpireLeases(ct);
        var job = await Claim(ct);
        if (job is null) return false;
        if (job.PayloadVersion != QuotationStoredMoney.EmailPayloadVersion)
        { await Finish(job, new("FAILED", job.PayloadVersion == 1 ? "CONTENT_POLICY_REVIEW_REQUIRED" : "PAYLOAD_VERSION_UNSUPPORTED"), ct); return true; }
        QuotationEmailPayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<QuotationEmailPayload>(protector.Unprotect(job.ProtectedPayload))
                ?? throw new InvalidOperationException();
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException)
        {
            await Finish(job, new("FAILED", "PAYLOAD_UNAVAILABLE"), ct); return true;
        }
        // No SMTP is called until claim AND preflight transactions have committed.
        if (!await Preflight(job, payload, ct)) return true;
        if (job.LeaseUntil <= clock.GetUtcNow())
        { await ExpireLeases(ct); return true; }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(config.SmtpTimeoutSeconds));
        var result = await QuotationSmtpAttempt.SendAsync(sender, payload, deadline.Token);
        await Finish(job, result, CancellationToken.None);
        return true;
    }

    private async Task ExpireLeases(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var expired = await db.QuotationEmailOutbox.FromSqlInterpolated($"""
            SELECT * FROM public.quotation_email_outbox WHERE state='PROCESSING' AND lease_until<={now}
            ORDER BY outbox_id LIMIT 25 FOR UPDATE SKIP LOCKED
            """).ToArrayAsync(ct);
        foreach (var job in expired)
        {
            job.State = "UNKNOWN"; job.ErrorCode = "LEASE_EXPIRED"; job.CompletedAt = now;
            job.ClaimGeneration++; job.ClaimedBy = null; job.LeaseUntil = null;
            var attempt = await db.QuotationEmailAttempts.SingleOrDefaultAsync(a => a.OutboxId == job.Id && a.AttemptNumber == job.AttemptCount, ct);
            if (attempt is not null && attempt.Outcome == "PROCESSING")
            { attempt.Outcome = "UNKNOWN"; attempt.CompletedAt = now; attempt.ErrorCode = "LEASE_EXPIRED"; }
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); db.ChangeTracker.Clear();
    }

    private async Task<QuotationEmailOutbox?> Claim(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var number = options.Value.OnlyQuotationNumber;
        var recipient = options.Value.OnlyRecipient;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var candidates = await db.QuotationEmailOutbox.FromSqlInterpolated($"""
            SELECT o.* FROM public.quotation_email_outbox o WHERE o.state='PENDING' AND o.available_at<={now}
            AND ({number} = '' OR EXISTS (
                SELECT 1 FROM public.quotations q JOIN public.email_action_tokens t ON t.email_action_token_id=o.token_id
                WHERE q.quotation_id=o.quotation_id AND q.quotation_number={number} AND t.recipient_email={recipient}))
            ORDER BY o.outbox_id LIMIT 1 FOR UPDATE OF o SKIP LOCKED
            """).ToArrayAsync(ct);
        var job = candidates.SingleOrDefault();
        if (job is null) return null;
        job.State = "PROCESSING"; job.ClaimedBy = Guid.NewGuid(); job.ClaimGeneration++;
        job.LeaseUntil = now.AddSeconds(options.Value.LeaseSeconds); job.AttemptCount++;
        var log = await db.EmailDeliveryLogs.SingleAsync(l => l.Id == job.EmailDeliveryLogId, ct);
        log.AttemptCount++;
        // Persist the claim before its journal INSERT so the DB guard can validate ownership;
        // both writes still commit/rollback together in this same transaction.
        await db.SaveChangesAsync(ct);
        db.QuotationEmailAttempts.Add(new() { OutboxId = job.Id, AttemptNumber = job.AttemptCount,
            WorkerId = job.ClaimedBy.Value, ClaimGeneration = job.ClaimGeneration, StartedAt = now });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); db.ChangeTracker.Clear();
        return job;
    }

    private async Task<(TransportRequest Request, Quotation Quote, EmailActionToken Token, QuotationEmailOutbox Current)?> Lock(QuotationEmailOutbox claim, CancellationToken ct)
    {
        var requestId = await db.Quotations.AsNoTracking().Where(q => q.Id == claim.QuotationId).Select(q => q.RequestId).SingleAsync(ct);
        var request = await db.TransportRequests.FromSqlInterpolated($"SELECT * FROM public.transport_requests WHERE request_id={requestId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        var quote = await db.Quotations.FromSqlInterpolated($"SELECT * FROM public.quotations WHERE quotation_id={claim.QuotationId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        var token = await db.EmailActionTokens.FromSqlInterpolated($"SELECT * FROM public.email_action_tokens WHERE email_action_token_id={claim.TokenId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        var current = await db.QuotationEmailOutbox.FromSqlInterpolated($"SELECT * FROM public.quotation_email_outbox WHERE outbox_id={claim.Id} FOR UPDATE")
            .SingleAsync(ct);
        var now = clock.GetUtcNow();
        return QuotationClaimRules.Owns(current, claim.ClaimedBy, claim.ClaimGeneration, now) ? (request, quote, token, current) : null;
    }

    private async Task<bool> Preflight(QuotationEmailOutbox claim, QuotationEmailPayload payload, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var locked = await Lock(claim, ct);
        if (locked is null) return false;
        var (request, quote, token, current) = locked.Value;
        var previous = await db.QuotationResponses.AsNoTracking().SingleOrDefaultAsync(r => r.QuotationId == quote.Id, ct);
        var errors = new QuotationDraftRules(clock).ValidateResend(quote, token, previous);
        var newer = await db.Quotations.AnyAsync(q => q.RequestId == quote.RequestId && q.VersionNumber > quote.VersionNumber && q.Status != QuotationStatus.Draft, ct);
        var wrongPayload = payload.Recipient != token.RecipientEmail || QuotationReplyToken.Hash(payload.Token) != token.TokenHash;
        var moneyValid = QuotationStoredMoney.IsValid(quote, await db.QuotationChargeItems.AsNoTracking().Where(l => l.QuotationId == quote.Id).ToArrayAsync(ct));
        var customer=await db.Customers.AsNoTracking().SingleOrDefaultAsync(c=>c.Id==request.CustomerId,ct);
        var validCustomer=QuotationDraftRules.ValidateCustomer(customer).Count==0&&string.Equals(customer!.Email,token.RecipientEmail,StringComparison.OrdinalIgnoreCase);
        if (errors.Count != 0 || newer || wrongPayload || !moneyValid || !validCustomer || new QuotationDraftRules(clock).ValidateRequest(request).Count != 0)
        {
            SetTerminal(current, "CANCELLED", "NO_LONGER_ELIGIBLE");
            await CompleteAttempt(current, "FAILED", "NO_LONGER_ELIGIBLE", ct);
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); db.ChangeTracker.Clear(); return false;
        }
        await tx.CommitAsync(ct); db.ChangeTracker.Clear(); return true;
    }

    private async Task Finish(QuotationEmailOutbox claim, QuotationSmtpResult result, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var locked = await Lock(claim, ct);
        if (locked is null)
        {
            // Lost claim cannot change quote/log/token/job, even when SMTP eventually succeeded.
            db.AuditLogs.Add(new() { ActorType = AuditActorType.System, Action = "QUOTATION_EMAIL_LATE_RESULT",
                EntityType = "QUOTATION_EMAIL_OUTBOX", EntityId = claim.Id, Description = result.State,
                CorrelationId = claim.ClaimGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture), CreatedAt = clock.GetUtcNow() });
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); db.ChangeTracker.Clear(); return;
        }
        var (_, _, _, current) = locked.Value;
        SetTerminal(current, result.State, result.ErrorCode);
        await CompleteAttempt(current, result.State, result.ErrorCode, ct);
        var log = await db.EmailDeliveryLogs.SingleAsync(l => l.Id == current.EmailDeliveryLogId, ct);
        if (result.State == "SENT")
        {
            log.Status = EmailDeliveryStatus.Sent; log.SentAt ??= clock.GetUtcNow(); log.ErrorMessage = null;
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.quotations SET sent_at=COALESCE(sent_at,{clock.GetUtcNow()}) WHERE quotation_id={current.QuotationId}", ct);
        }
        else if (log.Status != EmailDeliveryStatus.Sent)
        {
            log.Status = result.State == "FAILED" ? EmailDeliveryStatus.Failed : EmailDeliveryStatus.Pending;
            log.ErrorMessage = result.State == "FAILED" ? result.ErrorCode : null;
        }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); db.ChangeTracker.Clear();
    }

    private void SetTerminal(QuotationEmailOutbox job, string state, string? error)
    {
        job.State = state; job.ErrorCode = error; job.CompletedAt = clock.GetUtcNow();
        job.ClaimedBy = null; job.LeaseUntil = null; job.ClaimGeneration++;
    }
    private async Task CompleteAttempt(QuotationEmailOutbox job, string state, string? error, CancellationToken ct)
    {
        var attempt = await db.QuotationEmailAttempts.SingleAsync(a => a.OutboxId == job.Id && a.AttemptNumber == job.AttemptCount, ct);
        attempt.Outcome = state; attempt.ErrorCode = error; attempt.CompletedAt = clock.GetUtcNow();
    }
}
