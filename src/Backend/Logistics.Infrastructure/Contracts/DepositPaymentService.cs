using System.Globalization;
using System.Net;
using System.Text.Json;
using Logistics.Application.Contracts;
using Logistics.Application.Notifications;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Contracts;

public sealed class DepositPaymentService(
    LogisticsDbContext db,
    ContractDepositGateway links,
    VnPayQueryClient query,
    IOptions<VnPayOptions> settings,
    TimeProvider clock,
    INotificationWriter? notifications = null,
    DepositRecoveryCursor? recoveryCursor = null,
    ILogger<DepositPaymentService>? logger = null) : IDepositPaymentService
{
    private VnPayOptions Ready()
    {
        var options = settings.Value;
        if (!options.IsReady) throw new ContractUnavailableException("Thanh toán VNPay chưa được cấu hình.");
        return options;
    }

    public async Task<PublicDepositPage?> ReadPublicAsync(string token, CancellationToken ct)
    {
        var id = await links.ResolveAsync(token, ct);
        if (id is null) return null;
        var contract = await db.Contracts.AsNoTracking().SingleAsync(c => c.Id == id, ct);
        var status = await links.ReadAsync(id.Value, ct);
        var state = status.State == "AWAITING_PAYMENT" && !settings.Value.IsReady ? "UNAVAILABLE" : status.State;
        return new(state, contract.ContractNumber, contract.DepositAmount, status.DueAt,
            state == "AWAITING_PAYMENT", status.RequiresVerification);
    }

    public async Task<DepositPaymentRedirect> BeginAsync(string token, string ipAddress, CancellationToken ct)
    {
        var options = Ready(); // No payment row is written without all runtime settings.
        if (!IPAddress.TryParse(ipAddress, out var parsed))
            throw new ContractUnavailableException("Không xác định được địa chỉ kết nối hợp lệ.");
        var id = await links.ResolveAsync(token, ct) ?? throw new ContractUnavailableException("Liên kết cọc không hợp lệ.");
        var requestId = await db.Contracts.AsNoTracking().Where(c => c.Id == id).Select(c => c.RequestId).SingleAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM public.transport_requests WHERE request_id={requestId} FOR UPDATE", ct);
        var contract = await db.Contracts.FromSqlInterpolated(
            $"SELECT * FROM public.contracts WHERE contract_id={id} FOR UPDATE").SingleAsync(ct);
        var request = await db.TransportRequests.SingleAsync(r => r.Id == requestId, ct);
        var current = await db.CurrentContractRecords.AsNoTracking().AnyAsync(c => c.RequestId == requestId && c.ContractId == id, ct);
        var now = clock.GetUtcNow();
        if (!current || contract.Status != ContractStatus.Active || contract.AcceptedAt is null
            || contract.SentAt is null || contract.DepositDueAt is null || now >= contract.DepositDueAt
            || contract.DepositAmount <= 0 || request.Status != TransportRequestStatus.Approved || request.DeletedAt is not null)
            throw new ContractUnavailableException("Hợp đồng không còn đủ điều kiện nhận cọc.");
        if (await db.PaymentTransactions.AnyAsync(p => p.ContractId == id && p.Purpose == PaymentPurpose.Deposit
            && p.Status == PaymentStatus.Success, ct))
            throw new ContractUnavailableException("Khoản cọc đã được thanh toán.");
        var pending = await db.PaymentTransactions.SingleOrDefaultAsync(p => p.ContractId == id
            && p.Purpose == PaymentPurpose.Deposit && p.Status == PaymentStatus.Pending, ct);
        if (pending is not null)
        {
            if (pending.GatewayCreatedAt is null || pending.GatewayExpiresAt is null
                || pending.GatewayExpiresAt <= now || string.IsNullOrEmpty(pending.PaymentUrl)
                || string.IsNullOrEmpty(pending.MerchantReference)
                || !VnPayProtocol.MatchesStoredPaymentUrl(pending.PaymentUrl, options,
                    pending.MerchantReference, pending.ExpectedAmount,
                    pending.GatewayCreatedAt.Value, pending.GatewayExpiresAt.Value))
                throw new ContractUnavailableException("Giao dịch cũ đang cần xác minh; chưa thể tạo giao dịch mới.");
            await tx.CommitAsync(ct);
            return new(pending.PaymentUrl, true);
        }
        var expires = now.AddMinutes(15) < contract.DepositDueAt ? now.AddMinutes(15) : contract.DepositDueAt.Value;
        if (expires <= now.AddMinutes(1)) throw new ContractUnavailableException("Hạn cọc quá gần; không thể mở phiên thanh toán an toàn.");
        var merchantReference = Guid.NewGuid().ToString("N");
        var url = VnPayProtocol.PaymentUrl(options, merchantReference, contract.DepositAmount, now, expires, parsed.ToString());
        db.PaymentTransactions.Add(new PaymentTransaction
        {
            ContractId = id, Purpose = PaymentPurpose.Deposit, Provider = "VNPAY_SANDBOX",
            Status = PaymentStatus.Pending, ExpectedAmount = contract.DepositAmount,
            MerchantReference = merchantReference, GatewayCreatedAt = now, GatewayExpiresAt = expires,
            GatewayIp = parsed.ToString(), PaymentUrl = url, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(url, false);
    }

    public async Task<DepositCallbackResult> ProcessIpnAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct)
        => await ProcessResultAsync(fields, PaymentCallbackType.Ipn, ct);

    public async Task<PublicDepositPage?> ReadReturnAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct)
    {
        var options = Ready();
        if (!VnPayProtocol.Verify(fields, options.HashSecret)
            || !fields.TryGetValue("vnp_TmnCode", out var merchant) || merchant != options.TmnCode
            || !fields.TryGetValue("vnp_TxnRef", out var reference)) return null;
        var id = await db.PaymentTransactions.AsNoTracking().Where(p => p.MerchantReference == reference
                && p.Purpose == PaymentPurpose.Deposit && p.Provider == "VNPAY_SANDBOX")
            .Select(p => (long?)p.ContractId).SingleOrDefaultAsync(ct);
        if (id is null) return null;
        var contract = await db.Contracts.AsNoTracking().SingleAsync(c => c.Id == id, ct);
        if (!VnPayProtocol.MatchesPayment(fields, options, reference, contract.DepositAmount)) return null;
        var state = await links.ReadAsync(id.Value, ct);
        return new(state.State == "PAID" ? "PAID" : "VERIFYING",
            contract.ContractNumber, contract.DepositAmount, state.DueAt, false, state.State != "PAID");
    }

    internal async Task<DepositCallbackResult> ProcessResultAsync(IReadOnlyDictionary<string, string> fields,
        PaymentCallbackType source, CancellationToken ct)
    {
        var options = Ready();
        var validSignature = source == PaymentCallbackType.QueryDr
            ? VnPayProtocol.VerifyQueryResponse(fields, options.HashSecret)
            : VnPayProtocol.Verify(fields, options.HashSecret);
        if (!validSignature) return new("97", "Invalid signature");
        if (!fields.TryGetValue("vnp_TxnRef", out var reference) || string.IsNullOrWhiteSpace(reference))
            return new("01", "Order not found");
        var identity = await db.PaymentTransactions.AsNoTracking().Where(p => p.MerchantReference == reference
                && p.Purpose == PaymentPurpose.Deposit && p.Provider == "VNPAY_SANDBOX" && p.ContractId != null)
            .Select(p => new { p.Id, ContractId = p.ContractId!.Value, p.Contract!.RequestId }).SingleOrDefaultAsync(ct);
        if (identity is null) return new("01", "Order not found");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM public.transport_requests WHERE request_id={identity.RequestId} FOR UPDATE", ct);
        var contract = await db.Contracts.FromSqlInterpolated(
            $"SELECT * FROM public.contracts WHERE contract_id={identity.ContractId} FOR UPDATE").SingleAsync(ct);
        var payment = await db.PaymentTransactions.FromSqlInterpolated(
            $"SELECT * FROM public.payment_transactions WHERE payment_transaction_id={identity.Id} FOR UPDATE").SingleAsync(ct);
        if (payment.Purpose != PaymentPurpose.Deposit || payment.Provider != "VNPAY_SANDBOX"
            || payment.ContractId != contract.Id)
            return new("01", "Order not found");
        var validPayment = payment.ExpectedAmount == contract.DepositAmount && (source == PaymentCallbackType.QueryDr
            ? fields.TryGetValue("vnp_TmnCode", out var queryMerchant) && queryMerchant == options.TmnCode
              && fields.TryGetValue("vnp_Amount", out var queryAmount)
              && decimal.TryParse(queryAmount, NumberStyles.None, CultureInfo.InvariantCulture, out var queryMinor)
              && queryMinor == payment.ExpectedAmount * 100
              && VnPayProtocol.IsQueryPaymentResponse(fields)
            : VnPayProtocol.MatchesPayment(fields, options, reference, payment.ExpectedAmount));
        if (!validPayment)
            return new("04", "Invalid amount or merchant");
        if (payment.Status == PaymentStatus.Success)
        {
            if (fields.TryGetValue("vnp_TransactionNo", out var existingNo)
                && existingNo != payment.ProviderReference) return new("04", "Provider reference mismatch");
            await tx.CommitAsync(ct);
            return new("02", "Order already confirmed");
        }

        var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(VnPayProtocol.Canonical(fields) + source)));
        if (await db.PaymentCallbackLogs.AnyAsync(x => x.CallbackType == source && x.ProviderEventKey == fingerprint, ct))
        { await tx.CommitAsync(ct); return new("02", "Order already confirmed"); }
        var now = clock.GetUtcNow();
        var log = new PaymentCallbackLog
        {
            PaymentTransactionId = payment.Id, CallbackType = source, ProviderEventKey = fingerprint,
            RawPayload = JsonDocument.Parse(JsonSerializer.Serialize(fields)), IsSignatureValid = true,
            ProcessingStatus = PaymentCallbackProcessingStatus.Received, ReceivedAt = now
        };
        db.PaymentCallbackLogs.Add(log);
        fields.TryGetValue("vnp_ResponseCode", out var response);
        fields.TryGetValue("vnp_TransactionStatus", out var status);
        var success = response == "00" && status == "00";
        if (payment.Status != PaymentStatus.Pending && !(success && payment.Status == PaymentStatus.Failed))
            return new("02", "Order not pending");
        if (success)
        {
            if (!fields.TryGetValue("vnp_TransactionNo", out var providerNo) || string.IsNullOrWhiteSpace(providerNo)
                || !fields.TryGetValue("vnp_PayDate", out var date)
                || !DateTime.TryParseExact(date, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var localTime))
                return new("99", "Payment requires verification");
            var paidAt = new DateTimeOffset(localTime, TimeSpan.FromHours(7)).ToUniversalTime();
            var request = await db.TransportRequests.SingleAsync(r => r.Id == identity.RequestId, ct);
            var isCurrent = await db.CurrentContractRecords.AnyAsync(p => p.RequestId == request.Id
                && p.ContractId == contract.Id, ct);
            if (payment.Status == PaymentStatus.Failed || !isCurrent || contract.Status != ContractStatus.Active || contract.AcceptedAt is null
                || contract.SentAt is null || payment.GatewayCreatedAt is null
                || contract.DepositDueAt is null || paidAt > contract.DepositDueAt
                || payment.GatewayExpiresAt is null || paidAt > payment.GatewayExpiresAt
                || paidAt < payment.GatewayCreatedAt.Value.AddSeconds(-1) || request.Status != TransportRequestStatus.Approved
                || request.DeletedAt is not null)
            {
                log.ProcessingStatus = PaymentCallbackProcessingStatus.Rejected;
                log.ProcessedAt = now;
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new("99", "Payment requires reconciliation");
            }
            payment.Status = PaymentStatus.Success;
            payment.PaidAmount = payment.ExpectedAmount;
            payment.AmountComparisonStatus = AmountComparisonStatus.Exact;
            payment.PaidAt = paidAt;
            payment.ProviderReference = providerNo;
            request.Status = TransportRequestStatus.ReadyForDispatch;

            var writer = notifications ?? new NotificationWriter(db, clock);
            var amountText = (payment.PaidAmount ?? payment.ExpectedAmount).ToString("N0", CultureInfo.GetCultureInfo("vi-VN"));
            await writer.AddForActiveAdminsAsync(
                NotificationType.Payment,
                $"Đã thanh toán tiền cọc: {contract.ContractNumber}",
                $"Hợp đồng {contract.ContractNumber} đã hoàn tất thanh toán tiền cọc {amountText} đ.",
                "CONTRACT",
                contract.Id,
                ct);
        }
        else if ((status is "02" or "04" or "06")
            && response is not null
            && (source == PaymentCallbackType.Ipn || response == "00"))
        {
            payment.Status = PaymentStatus.Failed;
            payment.FailureCode = source == PaymentCallbackType.QueryDr ? status : response;
            payment.FailureMessage = "VNPay reported unsuccessful payment";
        }
        else return new("99", "Payment requires verification");
        log.ProcessingStatus = PaymentCallbackProcessingStatus.Processed;
        log.ProcessedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new("00", "Confirm Success");
    }

    public async Task<ContractDepositState> CheckResultAsync(long contractId, CancellationToken ct)
    {
        var pending = await db.PaymentTransactions.AsNoTracking().Where(p => p.ContractId == contractId
                && p.Purpose == PaymentPurpose.Deposit && p.Status == PaymentStatus.Pending)
            .Select(p => new { p.MerchantReference, p.GatewayCreatedAt })
            .SingleOrDefaultAsync(ct);
        if (pending?.MerchantReference is null || pending.GatewayCreatedAt is null)
            return await links.ReadAsync(contractId, ct);
        Ready();
        // Network IO occurs before acquiring any Request/Contract/Payment lock.
        var result = await query.QueryAsync(pending.MerchantReference, pending.GatewayCreatedAt.Value, ct);
        if (!result.TryGetValue("vnp_TxnRef", out var reference) || reference != pending.MerchantReference)
            throw new ContractUnavailableException("QueryDR trả về sai mã giao dịch; cần đối soát.");
        var verified = await ProcessResultAsync(result, PaymentCallbackType.QueryDr, ct);
        if (verified.RspCode is not ("00" or "02" or "99"))
            throw new ContractUnavailableException("QueryDR không hợp lệ; cần đối soát.");
        db.ChangeTracker.Clear();
        return await links.ReadAsync(contractId, ct);
    }

    public async Task<int> ExpireDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // Resolve ambiguous in-time attempts before considering expiry. QueryDR runs
        // without a database transaction; unresolved attempts stay pending.
        if (settings.Value.IsReady)
        {
            var cursor = recoveryCursor ?? new DepositRecoveryCursor();
            var snapshot = cursor.Snapshot();
            var unresolved = await LoadUnresolvedBatchAsync(now, snapshot.LastExpiresAt, snapshot.LastContractId, ct);
            if (unresolved.Count == 0 && snapshot.LastExpiresAt.HasValue)
            {
                cursor.Reset();
                unresolved = await LoadUnresolvedBatchAsync(now, null, 0, ct);
            }

            foreach (var item in unresolved)
            {
                try
                {
                    await CheckResultAsync(item.ContractId, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    db.ChangeTracker.Clear();
                    logger?.LogWarning(
                        "Deposit QueryDR recovery deferred for contract {ContractId} ({ErrorType}).",
                        item.ContractId,
                        e.GetType().Name);
                }
                finally
                {
                    if (!ct.IsCancellationRequested)
                    {
                        cursor.Advance(item.EarliestExpiresAt, item.ContractId);
                    }
                }
            }

            if (unresolved.Count < 20)
            {
                cursor.Reset();
            }
        }

        var due = await db.Contracts.AsNoTracking()
            .Where(c => c.Status == ContractStatus.Active
                && c.DepositDueAt != null
                && c.DepositDueAt <= now
                && !db.PaymentTransactions.Any(p =>
                    p.ContractId == c.Id
                    && p.Purpose == PaymentPurpose.Deposit
                    && (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Success)))
            .OrderBy(c => c.DepositDueAt)
            .ThenBy(c => c.Id)
            .Select(c => c.Id)
            .Take(50)
            .ToListAsync(ct);

        var expired = 0;
        foreach (var id in due)
        {
            var requestId = await db.Contracts.AsNoTracking()
                .Where(c => c.Id == id)
                .Select(c => c.RequestId)
                .SingleAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM public.transport_requests WHERE request_id={requestId} FOR UPDATE", ct);
            var c = await db.Contracts.FromSqlInterpolated(
                $"SELECT * FROM public.contracts WHERE contract_id={id} FOR UPDATE").SingleAsync(ct);
            if (c.Status == ContractStatus.Active
                && c.DepositDueAt <= clock.GetUtcNow()
                && !await db.PaymentTransactions.AnyAsync(p => p.ContractId == id
                    && p.Purpose == PaymentPurpose.Deposit
                    && (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Success), ct))
            {
                c.Status = ContractStatus.ExpiredUnpaidDeposit;
                await db.SaveChangesAsync(ct);
                expired++;
            }
            await tx.CommitAsync(ct);
        }
        return expired;
    }

    private async Task<List<(long ContractId, DateTimeOffset EarliestExpiresAt)>> LoadUnresolvedBatchAsync(
        DateTimeOffset now,
        DateTimeOffset? afterExpiresAt,
        long afterContractId,
        CancellationToken ct)
    {
        var grouped = db.PaymentTransactions.AsNoTracking()
            .Where(p => p.Purpose == PaymentPurpose.Deposit
                && p.Status == PaymentStatus.Pending
                && p.GatewayExpiresAt != null
                && p.GatewayExpiresAt <= now
                && p.ContractId != null)
            .GroupBy(p => p.ContractId!.Value)
            .Select(g => new
            {
                ContractId = g.Key,
                EarliestExpiresAt = g.Min(p => p.GatewayExpiresAt!.Value)
            });

        if (afterExpiresAt is { } cursorTime)
        {
            grouped = grouped.Where(x =>
                x.EarliestExpiresAt > cursorTime
                || (x.EarliestExpiresAt == cursorTime && x.ContractId > afterContractId));
        }

        var rows = await grouped
            .OrderBy(x => x.EarliestExpiresAt)
            .ThenBy(x => x.ContractId)
            .Take(20)
            .ToListAsync(ct);

        return rows.Select(x => (x.ContractId, x.EarliestExpiresAt)).ToList();
    }
}
