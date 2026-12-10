using System.Data;
using System.Security.Claims;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Api.Controllers;

[ApiController, Route("api/admin/final-payments"), Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class FinalPaymentsController(LogisticsDbContext db, IRequestFulfillmentService fulfillment, FinalPaymentGateway gateway) : ControllerBase
{
    public sealed record Confirm(Guid CommandId, long ContractId, long RootRowVersion, string Basis, string? Recipient = null);
    [HttpGet]
    public async Task<IActionResult> List(string? search, string? state, CancellationToken ct)
    {
        if (state is not (null or "waiting" or "pending" or "paid")) return BadRequest();
        var candidates = db.Contracts.AsNoTracking().Where(c => c.Request.RequestType == TransportRequestType.Normal &&
            c.Request.ParentRequestId == null && c.Request.DeletedAt == null &&
            (c.Request.Status == TransportRequestStatus.Completed || c.Request.Status == TransportRequestStatus.Closed));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            candidates = candidates.Where(c => c.ContractNumber.ToLower().Contains(term) ||
                c.Request.RequestCode.ToLower().Contains(term) || c.Request.Customer.CustomerName.ToLower().Contains(term) ||
                c.Request.Customer.CustomerCode.ToLower().Contains(term));
        }
        var rows = await candidates.OrderByDescending(c => c.RequestId).Select(c => new { c.RequestId, c.Id,
            c.Request.RequestCode, c.ContractNumber, c.Request.Customer.CustomerName, c.TotalAmount,
            Pending = db.PaymentTransactions.Any(p => p.ContractId == c.Id && p.Purpose == PaymentPurpose.FinalPayment &&
                (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Expired)),
            Paid = db.PaymentTransactions.Any(p => p.ContractId == c.Id && p.Purpose == PaymentPurpose.FinalPayment &&
                p.Status == PaymentStatus.Success) }).ToListAsync(ct);
        var result = new List<object>();
        foreach (var batch in rows.Chunk(100))
        {
            var progress = await fulfillment.ReadManyAsync(batch.Select(c => c.RequestId).Distinct().ToArray(), ct);
            foreach (var row in batch)
            {
                var e = progress[row.RequestId];
                if (e.CurrentContractId != row.Id || !(e.CanAssessFinalCollection || row.Paid && e.RootStatus == "CLOSED")) continue;
                var current = row.Paid ? "paid" : row.Pending ? "pending" : "waiting";
                if (state == null || state == current) result.Add(new { row.RequestId, row.RequestCode, row.ContractNumber,
                    row.CustomerName, row.TotalAmount, State = current });
            }
        }
        return Ok(result);
    }
    [HttpGet("{root:long:min(1)}")]
    public async Task<IActionResult> Detail(long root, [FromServices] Microsoft.Extensions.Options.IOptions<Logistics.Application.Contracts.ContractEmailOptions> emailSettings, CancellationToken ct)
    {
        await using var snapshot = db.Database.IsNpgsql()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        if (snapshot is not null) await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var evidence = await fulfillment.ReadAsync(root, ct);
        if (evidence.RootRequestId != root || evidence.CurrentContractId is not long id) return NotFound();
        var contract = await db.Contracts.Where(c => c.Id == id).Select(c => new { c.Id, c.ContractNumber,
            c.TotalAmount, c.DepositAmount, c.Request.Customer.CustomerName, c.Request.Customer.Email, c.AcceptedAt,
            EmailVerified = c.Request.Customer.IsActive && c.Request.Customer.EmailVerifiedAt != null }).SingleAsync(ct);
        var history = await db.PaymentTransactions.Where(p => p.ContractId == id).OrderByDescending(p => p.Id)
            .Select(p => new { p.Id, p.Purpose, p.Provider, p.Status, p.PaidAmount, p.ExpectedAmount, p.CreatedAt,
                p.PaidAt, p.ConfirmedByAccountId }).ToListAsync(ct);
        var providerEvents = await gateway.ReadManualSettlementEvents(id, ct);
        var staleBefore = DateTimeOffset.UtcNow.AddSeconds(-Math.Max(1, emailSettings.Value.LeaseSeconds));
        var emails = await db.Database.SqlQuery<MailHistory>($"""
            SELECT recipient AS "Recipient",
                CASE WHEN state='SENDING' AND created_at < {staleBefore} THEN 'UNKNOWN' ELSE state END AS "State",
                CASE WHEN state='SENDING' AND created_at < {staleBefore} THEN 'SMTP_OUTCOME_UNKNOWN' ELSE error_code END AS "ErrorCode",
                created_at AS "CreatedAt", completed_at AS "CompletedAt", actor AS "Actor"
            FROM public.final_payment_emails WHERE contract_id={id}
            ORDER BY id DESC
            """).ToListAsync(ct);
        var remaining = contract.TotalAmount - (await gateway.Paid(id, ct) ?? 0);
        var depositPaid = await gateway.Paid(id, ct, PaymentPurpose.Deposit) ?? 0;
        var canRecordManual = evidence.CanAssessFinalCollection && remaining > 0 &&
            !history.Any(p => p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Success);
        string? emailBlockedReason = null;
        if (evidence.CanAssessFinalCollection && remaining > 0)
        {
            var settings = emailSettings.Value;
            if (!FinalPaymentGateway.SupportsAmount(remaining)) emailBlockedReason = FinalPaymentGateway.UnsupportedAmountMessage;
            else if (!settings.Enabled || !settings.IsValid || !Logistics.Application.Contracts.ContractEmailPolicy.IsPaymentUrl(settings.PaymentPublicOrigin))
                emailBlockedReason = "Email thanh toán chưa khả dụng.";
            else if (!contract.EmailVerified) emailBlockedReason = "Email khách hàng chưa được xác minh.";
            else if (contract.AcceptedAt is null || !await OfficialPdf(id).AnyAsync(ct))
                emailBlockedReason = "Chưa có PDF chính thức của hợp đồng đã ký.";
            else if (emails.Any(m => m.State == "SENDING")) emailBlockedReason = "Email thanh toán đang được gửi.";
        }
        var canSendEmail = evidence.CanAssessFinalCollection && remaining > 0 && emailBlockedReason is null;
        var canCheckVnPay = history.Any(p => p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Pending);
        return Ok(new { evidence, contract = new { contract.Id, contract.ContractNumber, contract.TotalAmount, contract.DepositAmount,
                contract.CustomerName, contract.Email }, history, providerEvents, emails, remaining, depositPaid, canRecordManual,
            canSendEmail, canCheckVnPay, emailBlockedReason });
    }

    private IQueryable<ContractDocumentFile> OfficialPdf(long contractId) =>
        from export in db.ContractPdfExportRecords
        join file in db.ContractDocumentFileRecords on export.DocumentFileId equals file.Id
        where export.ContractId == contractId && file.ContractId == contractId && file.ContentType == "application/pdf"
        orderby export.ExportedAt descending, export.Id descending
        select file;

    [HttpPost("{root:long:min(1)}/reconcile")]
    public async Task<IActionResult> Reconcile(long root,CancellationToken ct)
    {
        var e=await fulfillment.ReadAsync(root,ct);
        if(e.RootRequestId!=root||e.CurrentContractId is not long id)return NotFound();
        await gateway.Reconcile(id,ct);
        return NoContent();
    }

    public sealed record MailHistory(string Recipient,string State,string? ErrorCode,DateTimeOffset CreatedAt,DateTimeOffset? CompletedAt,long Actor);
    [HttpPost("{root:long:min(1)}/email")]
    public async Task<IActionResult> Email(long root, Confirm input,
        [FromServices] Microsoft.Extensions.Options.IOptions<Logistics.Application.Contracts.ContractEmailOptions> settings,
        [FromServices] Logistics.Application.Contracts.IContractEmailTransport transport,CancellationToken ct)
    {
        if (input.CommandId == Guid.Empty) return BadRequest();
        if (!long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"),out var actor))return Unauthorized();
        var opt=settings.Value;
        if(!opt.Enabled || !opt.IsValid || !Logistics.Application.Contracts.ContractEmailPolicy.IsPaymentUrl(opt.PaymentPublicOrigin))
            return Problem("Chưa bật hoặc cấu hình email thanh toán.",statusCode:503);
        Logistics.Application.Contracts.ContractEmailPayload payload;
        string link;
        await using(var tx=await db.Database.BeginTransactionAsync(ct))
        {
            var e=await fulfillment.ReadForUpdateAsync(root,ct);
            if(e.RootRequestId!=root||!e.CanAssessFinalCollection||e.CurrentContractId!=input.ContractId||e.Basis!=input.Basis||e.RootRowVersion!=input.RootRowVersion)
                throw new ConflictException("Hồ sơ đã thay đổi hoặc chưa mở thu.");
            var c=await db.Contracts.Include(c=>c.Request.Customer).SingleAsync(c=>c.Id==input.ContractId,ct);
            var customer=c.Request.Customer;
            if(input.Recipient!=null&&!string.Equals(input.Recipient,customer.Email,StringComparison.OrdinalIgnoreCase))throw new ConflictException("Địa chỉ nhận đã thay đổi. Tải lại hồ sơ trước khi gửi.");
            if(!customer.IsActive||customer.EmailVerifiedAt==null)throw new ConflictException("Email khách chưa được xác minh.");
            var left=c.TotalAmount-(await gateway.Paid(c.Id,ct)??0);
            if(left<=0)throw new ConflictException("Không còn số tiền cần thu.");
            if(!FinalPaymentGateway.SupportsAmount(left))
                throw new ConflictException(FinalPaymentGateway.UnsupportedAmountMessage);
            var file=await OfficialPdf(c.Id).FirstOrDefaultAsync(ct);
            if(file==null||c.AcceptedAt==null)throw new ConflictException("Không tìm thấy PDF chính thức của hợp đồng đã ký.");
            var origin = new Uri(opt.PaymentPublicOrigin);
            var stalledBefore = DateTimeOffset.UtcNow.AddSeconds(-opt.LeaseSeconds);
            var active = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM public.final_payment_emails
                WHERE contract_id={c.Id} AND state='SENDING' AND created_at >= {stalledBefore}) AS "Value"
                """).SingleAsync(ct);
            if(active)throw new ConflictException("Email thanh toán đang được gửi. Hãy tải lại lịch sử để xem kết quả.");
            link=new Uri(origin,"/final-payment?token="+Uri.EscapeDataString(gateway.LinkToken(new(root,c.Id,actor)))).AbsoluteUri;
            payload=new(c.Id,c.ContractNumber,c.VersionNumber,customer.Email,c.TotalAmount,c.DepositAmount,c.AcceptedAt.Value,
                [new(file.StorageKey,file.OriginalName,file.ContentType,file.ByteLength,file.Sha256)],
                "Thanh toán phần còn lại · "+c.ContractNumber,
                $"<p>Số tiền còn phải thu theo hợp đồng {System.Net.WebUtility.HtmlEncode(c.ContractNumber)} là {left:N0} VND.</p><p><a href=\"__LOG25_PAYMENT_URL__\">Xem khoản thanh toán</a></p>");
            var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.final_payment_emails(contract_id,actor,command_id,recipient,state) VALUES ({c.Id},{actor},{input.CommandId},{customer.Email},'SENDING') ON CONFLICT(command_id) DO NOTHING",ct);
            if(inserted!=1) return Conflict("Thao tác đã tồn tại. Hãy tải lại lịch sử gửi.");
            await tx.CommitAsync(ct);
        }
        Logistics.Application.Contracts.ContractTransportResult outcome;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(opt.SmtpTimeoutSeconds));
        try{outcome=await transport.SendAsync(payload,link,timeout.Token);}
        catch(Exception ex) when(ex is not OutOfMemoryException){outcome=new("UNKNOWN","SMTP_OUTCOME_UNKNOWN");}
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.final_payment_emails SET state={outcome.State},error_code={outcome.ErrorCode},completed_at=now() WHERE command_id={input.CommandId}",CancellationToken.None);
        return outcome.State=="SENT"?NoContent():Problem("Gửi email chưa thành công hoặc chưa rõ kết quả. Kiểm tra lịch sử trước khi gửi lại.",statusCode:502);
    }
    [HttpPost("{root:long:min(1)}/manual")]
    public async Task<IActionResult> Manual(long root, Confirm input, CancellationToken ct)
    {
        if (input.CommandId == Guid.Empty) return BadRequest();
        if (!long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var actor)) return Unauthorized();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var evidence = await fulfillment.ReadForUpdateAsync(root, ct);
        if (evidence.RootRequestId != root || evidence.CurrentContractId != input.ContractId) return Conflict();
        var id = input.ContractId;
        if (evidence.RootStatus == "CLOSED" && await db.PaymentTransactions.AnyAsync(p => p.ContractId == id &&
            p.Purpose == PaymentPurpose.FinalPayment && p.Provider == "MANUAL" && p.CommandId == input.CommandId &&
            p.ConfirmedByAccountId == actor && p.Status == PaymentStatus.Success, ct)) return NoContent();
        if (!evidence.CanAssessFinalCollection || evidence.Basis != input.Basis || evidence.RootRowVersion != input.RootRowVersion)
            throw new ConflictException("Hồ sơ đã thay đổi hoặc chưa đủ điều kiện thu. Hãy tải lại.");
        if (await db.PaymentTransactions.AnyAsync(p => p.ContractId == id && p.Purpose == PaymentPurpose.FinalPayment &&
            p.Status == PaymentStatus.Success, ct))
            throw new ConflictException("Khoản cuối đã được ghi nhận.");
        var total = await db.Contracts.Where(c => c.Id == id).Select(c => c.TotalAmount).SingleAsync(ct);
        var amount = total - (await gateway.Paid(id, ct) ?? 0);
        if (amount <= 0) throw new ConflictException("Không còn số tiền phải thu.");
        var confirmedAt = DateTimeOffset.UtcNow;
        db.PaymentTransactions.Add(new() { ContractId = id, Purpose = PaymentPurpose.FinalPayment, Provider = "MANUAL",
            ConfirmedByAccountId = actor, CommandId = input.CommandId, ExpectedAmount = amount, PaidAmount = amount,
            PaidAt = confirmedAt, Status = PaymentStatus.Success, AmountComparisonStatus = AmountComparisonStatus.Exact });
        db.AuditLogs.Add(new(){ActorAccountId=actor,ActorType=AuditActorType.Admin,Action="FINAL_PAYMENT_MANUAL_CONFIRMED",
            EntityType="CONTRACT",EntityId=id,CreatedAt=confirmedAt,Description="Admin xác nhận đã thực thu phần còn lại",
            Metadata=System.Text.Json.JsonSerializer.SerializeToDocument(new{root,contractId=id,input.CommandId,amount})});
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_final_command" })
        {
            throw new ConflictException("Mã thao tác thanh toán đã được sử dụng.", ex);
        }
        await fulfillment.CloseAfterPaymentAsync(root, evidence.RootRowVersion, evidence.Basis, actor, ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }
}

