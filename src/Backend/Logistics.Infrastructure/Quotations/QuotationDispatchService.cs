using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Infrastructure.Staff;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Quotations;

public sealed class QuotationDispatchService(LogisticsDbContext db, IQuotationCommandRunner commands,
    IQuotationReadService read, IQuotationPayloadProtector protector, IOptions<QuotationDeliveryOptions> options,
    TimeProvider clock, IOptions<StaffWorkflowOptions>? staffWorkflow = null, QuotationPricingService? pricing = null) : IQuotationDispatchService
{
    public async Task<QuotationDispatchResponse> DispatchAsync(long actor, long id, string key, QuotationDispatchRequest input, bool resend, CancellationToken ct)
    {
        try { return await commands.RunAsync(actor, "POST", $"/api/quotations/{id}/{(resend ? "resend" : "send")}", key, input,
            commandId => Enqueue(actor, id, input, resend, commandId, ct), ct); }
        catch (Npgsql.PostgresException e) when (e.SqlState is "42P01" or "42703")
        { throw new QuotationDeliveryUnavailableException("Schema Báo giá chưa đồng bộ; cần quản trị viên kiểm tra migration trước khi gửi."); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "42P01" or "42703" })
        { throw new QuotationDeliveryUnavailableException("Schema Báo giá chưa đồng bộ; cần quản trị viên kiểm tra migration trước khi gửi."); }
    }

    private async Task<QuotationDispatchResponse> Enqueue(long actor, long id, QuotationDispatchRequest input, bool resend, long commandId, CancellationToken ct)
    {
        if (!options.Value.IsValid) throw new QuotationDeliveryUnavailableException("Chưa cấu hình QuotationDelivery: Enabled, PublicBaseUrl HTTPS, KeyRingPath và thời gian hợp lệ.");
        protector.EnsureReady();
        var requestId = await db.Quotations.AsNoTracking().Where(q => q.Id == id).Select(q => (long?)q.RequestId).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("Không tìm thấy báo giá.");
        var request = await db.TransportRequests.FromSqlInterpolated(
            $"SELECT * FROM public.transport_requests WHERE request_id={requestId} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(ct);
        var quote = await db.Quotations.FromSqlInterpolated(
            $"SELECT * FROM public.quotations WHERE quotation_id={id} FOR UPDATE").AsNoTracking().SingleAsync(ct);
        if (!input.RowVersion.HasValue || input.RowVersion != quote.RowVersion) throw new ConflictException("Báo giá đã thay đổi; hãy tải lại trước khi phát hành/gửi lại.");
        if (!resend && staffWorkflow?.Value.Enabled == true)
            InternalReviewRules.RequireApproved(quote.InternalReviewStatus);
        var rules = new QuotationDraftRules(clock);
        var eligibility = rules.ValidateRequest(request);
        if (eligibility.Count != 0) throw new ValidationException(eligibility);
        var customer=await db.Customers.FromSqlInterpolated($"SELECT * FROM public.customers WHERE customer_id={request!.CustomerId} FOR SHARE").AsNoTracking().SingleOrDefaultAsync(ct);
        var customerErrors=QuotationDraftRules.ValidateCustomer(customer);
        if(customerErrors.Count>0)throw new ValidationException(customerErrors);
        if(!resend&&await db.Contracts.AnyAsync(c=>c.RequestId==requestId&&(c.Status==ContractStatus.Active||c.AcceptedAt!=null),ct))
            throw new ConflictException("Có hợp đồng ACTIVE hoặc lịch sử ký cần đối soát; không phát hành báo giá thay thế.");
        var previous = await db.QuotationResponses.AsNoTracking().SingleOrDefaultAsync(r => r.QuotationId == id, ct);
        var now = clock.GetUtcNow();
        EmailActionToken token; EmailDeliveryLog log; string protectedPayload;
        if (resend)
        {
            var initial = await db.QuotationEmailOutbox.AsNoTracking().SingleOrDefaultAsync(o => o.QuotationId == id && o.Kind == "INITIAL", ct)
                ?? throw new ConflictException("Báo giá chưa được phát hành qua outbox; không tạo token thay thế dữ liệu cũ.");
            if (initial.PayloadVersion != QuotationStoredMoney.EmailPayloadVersion
                || !QuotationStoredMoney.IsValid(quote, await db.QuotationChargeItems.AsNoTracking().Where(l => l.QuotationId == id).ToArrayAsync(ct)))
                throw new ConflictException("Email/báo giá cũ cần đối soát quy tắc VND và giá cuối cùng; không sửa đè hoặc gửi lại nội dung cũ.");
            token = await db.EmailActionTokens.FromSqlInterpolated(
                $"SELECT * FROM public.email_action_tokens WHERE email_action_token_id={initial.TokenId} FOR UPDATE").AsNoTracking().SingleAsync(ct);
            var errors = rules.ValidateResend(quote, token, previous);
            if (errors.Count != 0) throw new ValidationException(errors);
            if(!string.Equals(customer!.Email,token.RecipientEmail,StringComparison.OrdinalIgnoreCase))throw new ConflictException("Email Customer đã thay đổi; không tự chuyển nội dung/token sang người nhận khác.");
            if (await db.Quotations.AnyAsync(q => q.RequestId == requestId && q.VersionNumber > quote.VersionNumber && q.Status != QuotationStatus.Draft, ct))
                throw new ConflictException("Báo giá đã bị thay thế.");
            var last = await db.QuotationEmailOutbox.AsNoTracking().Where(o => o.QuotationId == id).OrderByDescending(o => o.Id).FirstAsync(ct);
            if (last.State is "PENDING" or "PROCESSING") throw new ConflictException("Email đang chờ/đang xử lý; không xếp thêm yêu cầu gửi.");
            if (last.State == "UNKNOWN" && !input.ConfirmPossibleDuplicate)
                throw new BadRequestException("Email có thể đã được gửi. Cần xác nhận nguy cơ email trùng trước khi gửi lại.");
            protectedPayload = initial.ProtectedPayload;
            // Fail clearly on lost key; never mint a replacement token or alter recipient/content.
            var payload = JsonSerializer.Deserialize<QuotationEmailPayload>(protector.Unprotect(protectedPayload))
                ?? throw new QuotationDeliveryUnavailableException("Không đọc được nội dung email đã cố định.");
            if (QuotationReplyToken.Hash(payload.Token) != token.TokenHash || payload.Recipient != token.RecipientEmail)
                throw new ConflictException("Nội dung email/token không cùng ngữ cảnh.");
            log = await db.EmailDeliveryLogs.SingleAsync(l => l.Id == initial.EmailDeliveryLogId, ct);
        }
        else
        {
            var lines = await db.QuotationChargeItems.AsNoTracking().Where(l => l.QuotationId == id).ToArrayAsync(ct);
            var history = await db.Quotations.AsNoTracking().Where(q => q.RequestId == requestId).ToArrayAsync(ct);
            var errors = rules.ValidatePublication(quote, lines, history);
            if (errors.Count != 0) throw new ValidationException(errors);
            if (history.Any(q => q.VersionNumber > quote.VersionNumber && q.Status != QuotationStatus.Draft))
                throw new ConflictException("Không thể phát hành phiên bản thấp hơn bản đã phát hành.");
            if (quote.RoutePriceBasisJson is not null)
                await (pricing ?? throw new InvalidOperationException("Route pricing is unavailable."))
                    .VerifyPublicationAsync(quote, request, lines, ct);
            var total = 0m;
            foreach (var line in lines)
            {
                var amount = QuotationMoney.LineAmount(line.Quantity, line.UnitPrice); total = checked(total + amount);
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.quotation_charge_items SET amount={amount} WHERE quotation_charge_item_id={line.Id}", ct);
            }
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.quotations SET subtotal_amount={total}, total_amount={total}, discount_amount=0 WHERE quotation_id={id}", ct);
            var snapshot = await read.GetByIdAsync(id, ct);
            if (!snapshot.CustomerIsActive || !snapshot.CustomerIsEmailVerified || string.IsNullOrWhiteSpace(snapshot.CustomerEmail))
                throw new ConflictException("Customer phải hoạt động, đã xác minh email và có địa chỉ nhận hợp lệ.");
            var generated = QuotationReplyToken.Create();
            var link = new Uri(options.Value.PublicBaseUrl.TrimEnd('/') + "/quotation-response?token=" + Uri.EscapeDataString(generated.Token));
            var content = QuotationEmailTemplate.Render(snapshot, link);
            protectedPayload = protector.Protect(JsonSerializer.Serialize(new QuotationEmailPayload(snapshot.CustomerEmail, content.Subject, content.HtmlBody, generated.Token)));
            log = new EmailDeliveryLog { EmailType = EmailType.Quotation, RecipientEmail = snapshot.CustomerEmail,
                TemplateName = "quotation-v1", RelatedEntityType = "QUOTATION", RelatedEntityId = id,
                Status = EmailDeliveryStatus.Pending, CreatedAt = now };
            db.EmailDeliveryLogs.Add(log); await db.SaveChangesAsync(ct);
            token = new EmailActionToken { EmailDeliveryLogId = log.Id, Scope = EmailActionScope.Quotation,
                RelatedEntityId = id, RecipientEmail = snapshot.CustomerEmail, TokenHash = generated.Hash,
                CreatedAt = now, ExpiresAt = quote.ValidUntil };
            db.EmailActionTokens.Add(token); await db.SaveChangesAsync(ct);
            // Same Request lock as public reply: a concurrent acceptance either commits first and
            // blocks this command, or observes this publication and cannot accept the old quote.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.quotations SET status='SUPERSEDED'
                WHERE request_id={requestId} AND quotation_id<>{id} AND status='SENT'
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.quotations SET status='SENT' WHERE quotation_id={id}", ct);
        }
        var job = new QuotationEmailOutbox { QuotationId = id, TokenId = token.Id, EmailDeliveryLogId = log.Id,
            PayloadVersion = QuotationStoredMoney.EmailPayloadVersion,
            CommandId = commandId, Kind = resend ? "RESEND" : "INITIAL", ProtectedPayload = protectedPayload,
            CreatedAt = now, AvailableAt = now };
        db.QuotationEmailOutbox.Add(job);
        await db.SaveChangesAsync(ct);
        var published = await read.GetByIdAsync(id, ct);
        StaffScope.Audit(db, null, now, "QUOTATION", id,
            resend ? "QUOTATION_RESEND_QUEUED" : "QUOTATION_SEND_QUEUED",
            new { quote.VersionNumber, beforeVersion = quote.RowVersion, afterVersion = published.Quotation.RowVersion,
                beforeStatus = quote.Status.ToString(), afterStatus = published.Quotation.Status },
            fallbackAccountId: actor);
        await db.SaveChangesAsync(ct);
        if (quote.ValidUntil <= clock.GetUtcNow())
            throw new ValidationException(new Dictionary<string, string[]> { ["ValidUntil"] = ["Báo giá đã hết hạn trong lúc xử lý; chưa xếp email gửi."] });
        return new(published, new(id, job.State, null, null, quote.SentAt, false));
    }

    public async Task<QuotationDeliveryResponse> DeliveryAsync(long id, CancellationToken ct)
    {
        try { return await DeliveryCore(id, ct); }
        catch (Npgsql.PostgresException e) when (e.SqlState is "42P01" or "42703")
        { throw new QuotationDeliveryUnavailableException("Schema trạng thái email Báo giá chưa đồng bộ; cần quản trị viên kiểm tra migration outbox."); }
    }

    private async Task<QuotationDeliveryResponse> DeliveryCore(long id, CancellationToken ct)
    {
        var quote = await db.Quotations.AsNoTracking().SingleOrDefaultAsync(q => q.Id == id, ct)
            ?? throw new NotFoundException("Không tìm thấy báo giá.");
        var job = await db.QuotationEmailOutbox.AsNoTracking().Where(o => o.QuotationId == id).OrderByDescending(o => o.Id).FirstOrDefaultAsync(ct);
        var can = job is not null && job.PayloadVersion == QuotationStoredMoney.EmailPayloadVersion && job.State is not ("PENDING" or "PROCESSING") && quote.Status == QuotationStatus.Sent
            && quote.ValidUntil > clock.GetUtcNow() && !await db.QuotationResponses.AnyAsync(r => r.QuotationId == id, ct)
            && !await db.Quotations.AnyAsync(q => q.RequestId == quote.RequestId && q.VersionNumber > quote.VersionNumber && q.Status != QuotationStatus.Draft, ct);
        var error = job?.ErrorCode;
        if (can && !QuotationStoredMoney.IsValid(quote, await db.QuotationChargeItems.AsNoTracking().Where(l => l.QuotationId == id).ToArrayAsync(ct)))
        { can = false; error = "CONTENT_POLICY_REVIEW_REQUIRED"; }
        if (job is not null && job.PayloadVersion != QuotationStoredMoney.EmailPayloadVersion) error = "CONTENT_POLICY_REVIEW_REQUIRED";
        if (job?.State == "PENDING" && !options.Value.IsValid) error ??= "DELIVERY_SETUP_REQUIRED";
        return new(id, job?.State ?? "NOT_PUBLISHED", error, job?.CompletedAt, quote.SentAt, can);
    }
}
