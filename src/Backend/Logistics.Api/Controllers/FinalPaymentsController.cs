using System.Data;
using System.Globalization;
using System.Security.Claims;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Notifications;
using Logistics.Application.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Api.Controllers;

[ApiController, Route("api/admin/final-payments"), Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class FinalPaymentsController(
    LogisticsDbContext db,
    IRequestFulfillmentService fulfillment,
    FinalPaymentGateway gateway,
    INotificationWriter? notifications = null) : ControllerBase
{
    public sealed record Confirm(Guid CommandId, long? ContractId, long RootRowVersion, string Basis, string? Recipient = null, long? FrameworkAgreementId = null, long? OutsidePaymentAttemptId = null);
    [HttpGet]
    public async Task<IActionResult> List(string? search, string? state, CancellationToken ct)
    {
        if (state is not (null or "waiting" or "pending" or "paid")) return BadRequest();
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim().ToLower();

        await using var snapshot = db.Database.IsNpgsql() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            : null;
        if (snapshot is not null)
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        }

        var candidates = db.Contracts.AsNoTracking().Where(c => c.Request.RequestType == TransportRequestType.Normal &&
            c.Request.ParentRequestId == null && c.Request.DeletedAt == null &&
            (c.Request.Status == TransportRequestStatus.Completed || c.Request.Status == TransportRequestStatus.Closed));
        if (term is not null)
        {
            candidates = candidates.Where(c => c.ContractNumber.ToLower().Contains(term) ||
                c.Request.RequestCode.ToLower().Contains(term) || c.Request.Customer.CustomerName.ToLower().Contains(term) ||
                c.Request.Customer.CustomerCode.ToLower().Contains(term));
        }

        var projectedContracts = candidates.Select(c => new
        {
            c.RequestId,
            c.Id,
            c.Request.RequestCode,
            c.ContractNumber,
            c.Request.Customer.CustomerName,
            c.TotalAmount,
            Pending = db.PaymentTransactions.Any(p => p.ContractId == c.Id && p.Purpose == PaymentPurpose.FinalPayment &&
                (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Expired)),
            Paid = db.PaymentTransactions.Any(p => p.ContractId == c.Id && p.Purpose == PaymentPurpose.FinalPayment &&
                p.Status == PaymentStatus.Success)
        });
        projectedContracts = state switch
        {
            "paid" => projectedContracts.Where(x => x.Paid),
            "pending" => projectedContracts.Where(x => !x.Paid && x.Pending),
            "waiting" => projectedContracts.Where(x => !x.Paid && !x.Pending),
            _ => projectedContracts
        };
        var rows = await projectedContracts.OrderByDescending(c => c.RequestId).ToListAsync(ct);

        var frameworkCandidates =
            from r in db.TransportRequests.AsNoTracking()
            join fa in db.CustomerFrameworkAgreements.AsNoTracking() on r.FrameworkAgreementId equals (long?)fa.Id
            where r.RequestType == TransportRequestType.Normal &&
                r.ParentRequestId == null &&
                r.DeletedAt == null &&
                r.ApprovedAt != null &&
                r.AgreedTotalAmount != null &&
                r.AgreedTotalAmount > 0 &&
                (r.Status == TransportRequestStatus.Completed || r.Status == TransportRequestStatus.Closed)
            select new { Request = r, Agreement = fa };
        if (term is not null)
        {
            frameworkCandidates = frameworkCandidates.Where(x =>
                x.Agreement.AgreementNumber.ToLower().Contains(term) ||
                x.Request.RequestCode.ToLower().Contains(term) ||
                x.Request.Customer.CustomerName.ToLower().Contains(term) ||
                x.Request.Customer.CustomerCode.ToLower().Contains(term));
        }

        var projectedFrameworks = frameworkCandidates.Select(x => new
        {
            RequestId = x.Request.Id,
            AgreementId = x.Agreement.Id,
            x.Request.RequestCode,
            x.Agreement.AgreementNumber,
            x.Request.Customer.CustomerName,
            TotalAmount = x.Request.AgreedTotalAmount!.Value,
            Pending = db.PaymentTransactions.Any(p => p.RequestId == x.Request.Id && p.ContractId == null &&
                p.Purpose == PaymentPurpose.FinalPayment &&
                (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Expired)),
            Paid = db.PaymentTransactions.Any(p => p.RequestId == x.Request.Id && p.ContractId == null &&
                p.Purpose == PaymentPurpose.FinalPayment &&
                p.Status == PaymentStatus.Success)
        });
        projectedFrameworks = state switch
        {
            "paid" => projectedFrameworks.Where(x => x.Paid),
            "pending" => projectedFrameworks.Where(x => !x.Paid && x.Pending),
            "waiting" => projectedFrameworks.Where(x => !x.Paid && !x.Pending),
            _ => projectedFrameworks
        };
        var frameworkRows = await projectedFrameworks.OrderByDescending(x => x.RequestId).ToListAsync(ct);

        var allRequestIds = rows.Select(r => r.RequestId).Concat(frameworkRows.Select(r => r.RequestId)).Distinct().ToArray();
        var progress = new Dictionary<long, Logistics.Contracts.TransportRequests.RequestFulfillment>();
        foreach (var batch in allRequestIds.Chunk(100))
        {
            foreach (var pair in await fulfillment.ReadManyAsync(batch, ct))
            {
                progress[pair.Key] = pair.Value;
            }
        }

        var items = new List<(long RequestId, object Payload)>();
        foreach (var row in rows)
        {
            var e = progress[row.RequestId];
            if (e.CurrentContractId != row.Id || !(e.CanAssessFinalCollection || row.Paid && e.RootStatus == "CLOSED")) continue;
            var current = row.Paid ? "paid" : row.Pending ? "pending" : "waiting";
            if (state == null || state == current)
            {
                items.Add((row.RequestId, new
                {
                    row.RequestId,
                    row.RequestCode,
                    row.ContractNumber,
                    row.CustomerName,
                    row.TotalAmount,
                    State = current,
                    IsFramework = false,
                    FrameworkAgreementId = (long?)null,
                    FrameworkAgreementNumber = (string?)null
                }));
            }
        }

        foreach (var row in frameworkRows)
        {
            var e = progress[row.RequestId];
            if (e.CurrentContractId != null || e.FrameworkAgreementId != row.AgreementId || !(e.CanAssessFinalCollection || row.Paid && e.RootStatus == "CLOSED")) continue;
            var current = row.Paid ? "paid" : row.Pending ? "pending" : "waiting";
            if (state == null || state == current)
            {
                items.Add((row.RequestId, new
                {
                    row.RequestId,
                    row.RequestCode,
                    ContractNumber = row.AgreementNumber,
                    row.CustomerName,
                    row.TotalAmount,
                    State = current,
                    IsFramework = true,
                    FrameworkAgreementId = (long?)row.AgreementId,
                    FrameworkAgreementNumber = (string?)row.AgreementNumber
                }));
            }
        }

        if (snapshot is not null)
        {
            await snapshot.CommitAsync(ct);
        }

        return Ok(items.OrderByDescending(i => i.RequestId).Select(i => i.Payload).ToList());
    }
    [HttpGet("{root:long:min(1)}")]
    public async Task<IActionResult> Detail(long root, [FromServices] Microsoft.Extensions.Options.IOptions<Logistics.Application.Contracts.ContractEmailOptions> emailSettings, CancellationToken ct)
    {
        await using var snapshot = db.Database.IsNpgsql()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        if (snapshot is not null) await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var evidence = await fulfillment.ReadAsync(root, ct);
        if (evidence.RootRequestId != root) return NotFound();

        var staleBefore = DateTimeOffset.UtcNow.AddSeconds(-Math.Max(1, emailSettings.Value.LeaseSeconds));
        if (evidence.CurrentContractId is long id)
        {
            var contract = await db.Contracts.Where(c => c.Id == id).Select(c => new
            {
                c.Id,
                c.ContractNumber,
                c.TotalAmount,
                c.DepositAmount,
                c.Request.Customer.CustomerName,
                c.Request.Customer.Email,
                c.AcceptedAt,
                EmailVerified = c.Request.Customer.IsActive && c.Request.Customer.EmailVerifiedAt != null
            }).SingleAsync(ct);
            var history = await db.PaymentTransactions.Where(p => p.ContractId == id).OrderByDescending(p => p.Id)
                .Select(p => new { p.Id, p.Purpose, p.Provider, p.Status, p.PaidAmount, p.ExpectedAmount, p.CreatedAt,
                    p.PaidAt, p.ConfirmedByAccountId, p.GatewayExpiresAt }).ToListAsync(ct);
            var providerEvents = await gateway.ReadManualSettlementEvents(id, ct);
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
            var contractPending = history.FirstOrDefault(p => p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Pending);
            var contractCheckoutExpired = contractPending != null
                && gateway.IsExpiredCheckout(contractPending.Provider, contractPending.GatewayExpiresAt);
            var canRecordManual = evidence.CanAssessFinalCollection && remaining > 0 &&
                (contractPending == null || contractCheckoutExpired) &&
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
            return Ok(new
            {
                evidence,
                contract = new
                {
                    contract.Id,
                    contract.ContractNumber,
                    contract.TotalAmount,
                    contract.DepositAmount,
                    contract.CustomerName,
                    contract.Email,
                    IsFramework = false,
                    FrameworkAgreementId = (long?)null,
                    FrameworkAgreementNumber = (string?)null
                },
                history,
                providerEvents,
                emails,
                remaining,
                depositPaid,
                canRecordManual,
                outsidePaymentAttemptId = contractCheckoutExpired ? contractPending?.Id : null,
                canSendEmail,
                canCheckVnPay,
                emailBlockedReason
            });
        }

        if (evidence.FrameworkAgreementId is not long faId || evidence.AgreedTotalAmount is not decimal agreedTotal)
            return NotFound();

        var frameworkInfo = await (
            from r in db.TransportRequests.AsNoTracking()
            join fa in db.CustomerFrameworkAgreements.AsNoTracking() on r.FrameworkAgreementId equals (long?)fa.Id
            where r.Id == root && fa.Id == faId
            select new
            {
                fa.AgreementNumber,
                r.Customer.CustomerName,
                r.Customer.Email,
                EmailVerified = r.Customer.IsActive && r.Customer.EmailVerifiedAt != null
            }).SingleOrDefaultAsync(ct);
        if (frameworkInfo is null) return NotFound();

        var fwHistory = await db.PaymentTransactions.Where(p => p.RequestId == root && p.ContractId == null)
            .OrderByDescending(p => p.Id)
            .Select(p => new { p.Id, p.Purpose, p.Provider, p.Status, p.PaidAmount, p.ExpectedAmount, p.CreatedAt,
                p.PaidAt, p.ConfirmedByAccountId, p.GatewayExpiresAt }).ToListAsync(ct);
        var fwProviderEvents = await gateway.ReadManualSettlementEventsForRequest(root, ct);
        var fwEmails = await db.Database.SqlQuery<MailHistory>($"""
            SELECT recipient AS "Recipient",
                CASE WHEN state='SENDING' AND created_at < {staleBefore} THEN 'UNKNOWN' ELSE state END AS "State",
                CASE WHEN state='SENDING' AND created_at < {staleBefore} THEN 'SMTP_OUTCOME_UNKNOWN' ELSE error_code END AS "ErrorCode",
                created_at AS "CreatedAt", completed_at AS "CompletedAt", actor AS "Actor"
            FROM public.final_payment_emails WHERE request_id={root}
            ORDER BY id DESC
            """).ToListAsync(ct);
        var fwRemaining = agreedTotal - (await gateway.PaidForRequest(root, ct) ?? 0);
        var pending = fwHistory.FirstOrDefault(p => p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Pending);
        var expired = pending != null && gateway.IsExpiredCheckout(pending.Provider, pending.GatewayExpiresAt);
        var fwCanRecordManual = evidence.CanAssessFinalCollection && fwRemaining > 0 &&
            (pending == null || expired) && !fwHistory.Any(p => p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Success);
        string? fwEmailBlockedReason = null;
        if (evidence.CanAssessFinalCollection && fwRemaining > 0)
        {
            var settings = emailSettings.Value;
            if (!FinalPaymentGateway.SupportsAmount(fwRemaining)) fwEmailBlockedReason = FinalPaymentGateway.UnsupportedAmountMessage;
            else if (!settings.Enabled || !settings.IsValid || !Logistics.Application.Contracts.ContractEmailPolicy.IsPaymentUrl(settings.PaymentPublicOrigin))
                fwEmailBlockedReason = "Email thanh toán chưa khả dụng.";
            else if (!frameworkInfo.EmailVerified) fwEmailBlockedReason = "Email khách hàng chưa được xác minh.";
            else if (fwEmails.Any(m => m.State == "SENDING")) fwEmailBlockedReason = "Email thanh toán đang được gửi.";
        }
        var fwCanSendEmail = evidence.CanAssessFinalCollection && fwRemaining > 0 && fwEmailBlockedReason is null;
        var fwHasManualSuccess = fwHistory.Any(p =>
            p.Purpose == PaymentPurpose.FinalPayment
            && p.Provider == "MANUAL"
            && p.Status == PaymentStatus.Success);
        var fwReconciledQueryDrIds = fwProviderEvents
            .Where(e => e.Source == "QueryDR"
                && FinalPaymentGateway.IsTerminalProviderEvidence(e.ResponseCode, e.TransactionStatus, e.ProviderCollected))
            .Select(e => e.PaymentId)
            .ToHashSet();
        var fwCanCheckVnPay = fwHistory.Any(p =>
            p.Purpose == PaymentPurpose.FinalPayment
            && p.Provider == "VNPAY_SANDBOX"
            && (p.Status == PaymentStatus.Pending
                || (fwHasManualSuccess
                    && p.Status == PaymentStatus.Expired
                    && !fwReconciledQueryDrIds.Contains(p.Id))));
        return Ok(new
        {
            evidence,
            contract = new
            {
                Id = (long?)null,
                ContractNumber = frameworkInfo.AgreementNumber,
                TotalAmount = agreedTotal,
                DepositAmount = 0m,
                frameworkInfo.CustomerName,
                frameworkInfo.Email,
                IsFramework = true,
                FrameworkAgreementId = (long?)faId,
                FrameworkAgreementNumber = frameworkInfo.AgreementNumber
            },
            history = fwHistory,
            providerEvents = fwProviderEvents,
            emails = fwEmails,
            remaining = fwRemaining,
            depositPaid = 0m,
            canRecordManual = fwCanRecordManual,
            outsidePaymentAttemptId = expired ? pending?.Id : null,
            canSendEmail = fwCanSendEmail,
            canCheckVnPay = fwCanCheckVnPay,
            emailBlockedReason = fwEmailBlockedReason
        });
    }

    private IQueryable<ContractDocumentFile> OfficialPdf(long contractId) =>
        from export in db.ContractPdfExportRecords
        join file in db.ContractDocumentFileRecords on export.DocumentFileId equals file.Id
        where export.ContractId == contractId && file.ContractId == contractId && file.ContentType == "application/pdf"
        orderby export.ExportedAt descending, export.Id descending
        select file;

    [HttpPost("{root:long:min(1)}/reconcile")]
    public async Task<IActionResult> Reconcile(long root, CancellationToken ct)
    {
        var e = await fulfillment.ReadAsync(root, ct);
        if (e.RootRequestId != root) return NotFound();
        if (e.CurrentContractId is long id)
        {
            await gateway.Reconcile(id, ct);
            return NoContent();
        }
        if (e.FrameworkAgreementId.HasValue)
        {
            await gateway.ReconcileForRequest(root, ct);
            return NoContent();
        }
        return NotFound();
    }

    private static bool IsSettlementConflict(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: "55P03" or "40P01" or "40001" or "P1041" or "P1043" or "P1044" })
            {
                return true;
            }
        }
        return false;
    }

    public sealed record MailHistory(string Recipient,string State,string? ErrorCode,DateTimeOffset CreatedAt,DateTimeOffset? CompletedAt,long Actor);
    [HttpPost("{root:long:min(1)}/email")]
    public async Task<IActionResult> Email(long root, Confirm input,
        [FromServices] Microsoft.Extensions.Options.IOptions<Logistics.Application.Contracts.ContractEmailOptions> settings,
        [FromServices] Logistics.Application.Contracts.IContractEmailTransport transport, CancellationToken ct)
    {
        if (input.CommandId == Guid.Empty) return BadRequest();
        if (input.ContractId.HasValue == input.FrameworkAgreementId.HasValue) return BadRequest();
        if (!long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var actor)) return Unauthorized();
        var opt = settings.Value;
        if (!opt.Enabled || !opt.IsValid || !Logistics.Application.Contracts.ContractEmailPolicy.IsPaymentUrl(opt.PaymentPublicOrigin))
            return Problem("Chưa bật hoặc cấu hình email thanh toán.", statusCode: 503);
        Logistics.Application.Contracts.ContractEmailPayload payload;
        string link;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var e = await fulfillment.ReadForUpdateAsync(root, ct);
            if (e.RootRequestId != root || !e.CanAssessFinalCollection || e.Basis != input.Basis || e.RootRowVersion != input.RootRowVersion)
                throw new ConflictException("Hồ sơ đã thay đổi hoặc chưa mở thu.");
            var origin = new Uri(opt.PaymentPublicOrigin);
            var stalledBefore = DateTimeOffset.UtcNow.AddSeconds(-opt.LeaseSeconds);
            string recipientEmail;
            if (input.ContractId is long contractId)
            {
                if (e.CurrentContractId != contractId)
                    throw new ConflictException("Hồ sơ đã thay đổi hoặc chưa mở thu.");
                var c = await db.Contracts.Include(c => c.Request.Customer).SingleAsync(c => c.Id == contractId, ct);
                var customer = c.Request.Customer;
                if (input.Recipient != null && !string.Equals(input.Recipient, customer.Email, StringComparison.OrdinalIgnoreCase))
                    throw new ConflictException("Địa chỉ nhận đã thay đổi. Tải lại hồ sơ trước khi gửi.");
                if (!customer.IsActive || customer.EmailVerifiedAt == null)
                    throw new ConflictException("Email khách chưa được xác minh.");
                var left = c.TotalAmount - (await gateway.Paid(c.Id, ct) ?? 0);
                if (left <= 0) throw new ConflictException("Không còn số tiền cần thu.");
                if (!FinalPaymentGateway.SupportsAmount(left))
                    throw new ConflictException(FinalPaymentGateway.UnsupportedAmountMessage);
                var file = await OfficialPdf(c.Id).FirstOrDefaultAsync(ct);
                if (file == null || c.AcceptedAt == null)
                    throw new ConflictException("Không tìm thấy PDF chính thức của hợp đồng đã ký.");
                var active = await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM public.final_payment_emails
                    WHERE contract_id={c.Id} AND state='SENDING' AND created_at >= {stalledBefore}) AS "Value"
                    """).SingleAsync(ct);
                if (active) throw new ConflictException("Email thanh toán đang được gửi. Hãy tải lại lịch sử để xem kết quả.");
                link = new Uri(origin, "/final-payment?token=" + Uri.EscapeDataString(gateway.LinkToken(new(root, c.Id, actor)))).AbsoluteUri;
                recipientEmail = customer.Email;
                payload = new(c.Id, c.ContractNumber, c.VersionNumber, recipientEmail, c.TotalAmount, c.DepositAmount, c.AcceptedAt.Value,
                    [new(file.StorageKey, file.OriginalName, file.ContentType, file.ByteLength, file.Sha256)],
                    "Thanh toán phần còn lại · " + c.ContractNumber,
                    $"<p>Số tiền còn phải thu theo hợp đồng {System.Net.WebUtility.HtmlEncode(c.ContractNumber)} là {left:N0} VND.</p><p><a href=\"__LOG25_PAYMENT_URL__\">Xem khoản thanh toán</a></p>");
                var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.final_payment_emails(contract_id,actor,command_id,recipient,state) VALUES ({c.Id},{actor},{input.CommandId},{recipientEmail},'SENDING') ON CONFLICT(command_id) DO NOTHING", ct);
                if (inserted != 1) return Conflict("Thao tác đã tồn tại. Hãy tải lại lịch sử gửi.");
            }
            else
            {
                var faId = input.FrameworkAgreementId!.Value;
                if (e.CurrentContractId != null || !e.FrameworkSettlementReady || e.FrameworkAgreementId != faId || e.AgreedTotalAmount is not decimal agreedTotal)
                    throw new ConflictException("Hồ sơ hợp đồng nguyên tắc đã thay đổi hoặc chưa mở thu.");
                var info = await (
                    from r in db.TransportRequests.Include(r => r.Customer)
                    join fa in db.CustomerFrameworkAgreements.AsNoTracking() on r.FrameworkAgreementId equals (long?)fa.Id
                    where r.Id == root && fa.Id == faId
                    select new { r.RequestCode, r.ApprovedAt, r.Customer, fa.AgreementNumber }).SingleAsync(ct);
                if (input.Recipient != null && !string.Equals(input.Recipient, info.Customer.Email, StringComparison.OrdinalIgnoreCase))
                    throw new ConflictException("Địa chỉ nhận đã thay đổi. Tải lại hồ sơ trước khi gửi.");
                if (!info.Customer.IsActive || info.Customer.EmailVerifiedAt == null)
                    throw new ConflictException("Email khách chưa được xác minh.");
                var left = agreedTotal - (await gateway.PaidForRequest(root, ct) ?? 0);
                if (left <= 0) throw new ConflictException("Không còn số tiền cần thu.");
                if (!FinalPaymentGateway.SupportsAmount(left))
                    throw new ConflictException(FinalPaymentGateway.UnsupportedAmountMessage);
                var active = await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM public.final_payment_emails
                    WHERE request_id={root} AND state='SENDING' AND created_at >= {stalledBefore}) AS "Value"
                    """).SingleAsync(ct);
                if (active) throw new ConflictException("Email thanh toán đang được gửi. Hãy tải lại lịch sử để xem kết quả.");
                link = new Uri(origin, "/final-payment?token=" + Uri.EscapeDataString(gateway.LinkToken(new(root, null, actor, faId)))).AbsoluteUri;
                recipientEmail = info.Customer.Email;
                payload = new(0, info.AgreementNumber, 1, recipientEmail, agreedTotal, 0m, info.ApprovedAt ?? DateTimeOffset.UtcNow,
                    [],
                    "Thanh toán đơn hợp đồng nguyên tắc · " + info.RequestCode,
                    $"<p>Số tiền cần thanh toán cho đơn {System.Net.WebUtility.HtmlEncode(info.RequestCode)} theo hợp đồng nguyên tắc {System.Net.WebUtility.HtmlEncode(info.AgreementNumber)} là {left:N0} VND.</p><p><a href=\"__LOG25_PAYMENT_URL__\">Xem khoản thanh toán</a></p>");
                var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.final_payment_emails(request_id,actor,command_id,recipient,state) VALUES ({root},{actor},{input.CommandId},{recipientEmail},'SENDING') ON CONFLICT(command_id) DO NOTHING", ct);
                if (inserted != 1) return Conflict("Thao tác đã tồn tại. Hãy tải lại lịch sử gửi.");
            }
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (IsSettlementConflict(ex))
        {
            db.ChangeTracker.Clear();
            throw new ConflictException("Hồ sơ đang được xử lý đồng thời. Hãy tải lại trước khi thử lại.", ex);
        }
        Logistics.Application.Contracts.ContractTransportResult outcome;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(opt.SmtpTimeoutSeconds));
        try { outcome = await transport.SendAsync(payload, link, timeout.Token); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { outcome = new("UNKNOWN", "SMTP_OUTCOME_UNKNOWN"); }
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.final_payment_emails SET state={outcome.State},error_code={outcome.ErrorCode},completed_at=now() WHERE command_id={input.CommandId}", CancellationToken.None);
        return outcome.State == "SENT" ? NoContent() : Problem("Gửi email chưa thành công hoặc chưa rõ kết quả. Kiểm tra lịch sử trước khi gửi lại.", statusCode: 502);
    }
    [HttpPost("{root:long:min(1)}/manual")]
    public async Task<IActionResult> Manual(long root, Confirm input, CancellationToken ct)
    {
        if (input.CommandId == Guid.Empty) return BadRequest();
        if (input.ContractId.HasValue == input.FrameworkAgreementId.HasValue) return BadRequest();
        if (!long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var actor)) return Unauthorized();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var evidence = await fulfillment.ReadForUpdateAsync(root, ct);
            if (evidence.RootRequestId != root) return Conflict();

            if (input.ContractId is long id)
            {
                if (evidence.CurrentContractId != id) return Conflict();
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
                var pending = await db.PaymentTransactions.SingleOrDefaultAsync(p => p.ContractId == id
                    && p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Pending, ct);
                ValidateOutsidePaymentAttempt(pending, input.OutsidePaymentAttemptId);
                // Keep the expired link's attempt queryable for LOG-34 reconciliation after manual settlement.
                var confirmedAt = DateTimeOffset.UtcNow;
                db.PaymentTransactions.Add(new()
                {
                    ContractId = id,
                    Purpose = PaymentPurpose.FinalPayment,
                    Provider = "MANUAL",
                    ConfirmedByAccountId = actor,
                    CommandId = input.CommandId,
                    ExpectedAmount = amount,
                    PaidAmount = amount,
                    PaidAt = confirmedAt,
                    Status = PaymentStatus.Success,
                    AmountComparisonStatus = AmountComparisonStatus.Exact
                });
                db.AuditLogs.Add(new()
                {
                    ActorAccountId = actor,
                    ActorType = AuditActorType.Admin,
                    Action = "FINAL_PAYMENT_MANUAL_CONFIRMED",
                    EntityType = "CONTRACT",
                    EntityId = id,
                    CreatedAt = confirmedAt,
                    Description = "Admin xác nhận đã thực thu phần còn lại",
                    Metadata = System.Text.Json.JsonSerializer.SerializeToDocument(new { root, contractId = id, input.CommandId, input.OutsidePaymentAttemptId, amount })
                });
                var writer = notifications ?? new NotificationWriter(db, TimeProvider.System);
                await writer.AddForActiveAdminsAsync(
                    NotificationType.Payment,
                    "Đã xác nhận thanh toán cuối",
                    $"Quản trị viên đã xác nhận thực thu {amount.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} đ.",
                    "CONTRACT",
                    id,
                    ct);
            }
            else
            {
                var faId = input.FrameworkAgreementId!.Value;
                if (evidence.CurrentContractId != null || evidence.FrameworkAgreementId != faId) return Conflict();
                if (evidence.RootStatus == "CLOSED" && await db.PaymentTransactions.AnyAsync(p => p.RequestId == root && p.ContractId == null &&
                    p.Purpose == PaymentPurpose.FinalPayment && p.Provider == "MANUAL" && p.CommandId == input.CommandId &&
                    p.ConfirmedByAccountId == actor && p.Status == PaymentStatus.Success, ct)) return NoContent();
                if (!evidence.CanAssessFinalCollection || !evidence.FrameworkSettlementReady || evidence.Basis != input.Basis || evidence.RootRowVersion != input.RootRowVersion)
                    throw new ConflictException("Hồ sơ đã thay đổi hoặc chưa đủ điều kiện thu. Hãy tải lại.");
                if (await db.PaymentTransactions.AnyAsync(p => p.RequestId == root && p.ContractId == null &&
                    p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Success, ct))
                    throw new ConflictException("Khoản cuối đã được ghi nhận.");
                var amount = (evidence.AgreedTotalAmount ?? 0m) - (await gateway.PaidForRequest(root, ct) ?? 0);
                if (amount <= 0) throw new ConflictException("Không còn số tiền phải thu.");
                var pending = await db.PaymentTransactions.SingleOrDefaultAsync(p => p.RequestId == root &&
                    p.ContractId == null && p.Purpose == PaymentPurpose.FinalPayment && p.Status == PaymentStatus.Pending, ct);
                ValidateOutsidePaymentAttempt(pending, input.OutsidePaymentAttemptId);
                if (pending != null)
                {
                    // Expiry describes the checkout URL only. A late IPN is still recorded by the gateway.
                    pending.Status = PaymentStatus.Expired;
                    await db.SaveChangesAsync(ct);
                }
                var confirmedAt = DateTimeOffset.UtcNow;
                db.PaymentTransactions.Add(new()
                {
                    RequestId = root,
                    ContractId = null,
                    Purpose = PaymentPurpose.FinalPayment,
                    Provider = "MANUAL",
                    ConfirmedByAccountId = actor,
                    CommandId = input.CommandId,
                    ExpectedAmount = amount,
                    PaidAmount = amount,
                    PaidAt = confirmedAt,
                    Status = PaymentStatus.Success,
                    AmountComparisonStatus = AmountComparisonStatus.Exact
                });
                db.AuditLogs.Add(new()
                {
                    ActorAccountId = actor,
                    ActorType = AuditActorType.Admin,
                    Action = "FINAL_PAYMENT_MANUAL_CONFIRMED",
                    EntityType = "TRANSPORT_REQUEST",
                    EntityId = root,
                    CreatedAt = confirmedAt,
                    Description = "Admin xác nhận đã thực thu đơn hợp đồng nguyên tắc",
                    Metadata = System.Text.Json.JsonSerializer.SerializeToDocument(new { root, frameworkAgreementId = faId, input.CommandId, input.OutsidePaymentAttemptId, amount })
                });
                var writer = notifications ?? new NotificationWriter(db, TimeProvider.System);
                await writer.AddForActiveAdminsAsync(
                    NotificationType.Payment,
                    "Đã xác nhận thanh toán cuối (Khách quen)",
                    $"Quản trị viên đã xác nhận thực thu {amount.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} đ cho đơn khách quen.",
                    "TRANSPORT_REQUEST",
                    root,
                    ct);
            }

            await db.SaveChangesAsync(ct);
            await fulfillment.CloseAfterPaymentAsync(root, evidence.RootRowVersion, evidence.Basis, actor, ct);
            await tx.CommitAsync(ct);
            return NoContent();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_final_command" })
        {
            db.ChangeTracker.Clear();
            throw new ConflictException("Mã thao tác thanh toán đã được sử dụng.", ex);
        }
        catch (Exception ex) when (IsSettlementConflict(ex))
        {
            db.ChangeTracker.Clear();
            throw new ConflictException("Hồ sơ hoặc giao dịch thanh toán đang thay đổi đồng thời. Hãy tải lại trước khi xác nhận lại.", ex);
        }
    }

    private void ValidateOutsidePaymentAttempt(PaymentTransaction? pending, long? expectedAttemptId)
    {
        if (pending?.Id != expectedAttemptId ||
            pending != null && !gateway.IsExpiredCheckout(pending.Provider, pending.GatewayExpiresAt))
            throw new ConflictException("Giao dịch VNPay đang chờ hoặc đã thay đổi. Hãy tải lại trước khi xác nhận thực thu ngoài kênh.");
    }
}

