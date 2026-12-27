using System.Globalization;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Application.Notifications;
using Logistics.Application.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Contracts;

public sealed class FinalPaymentGateway(
    LogisticsDbContext db,
    IRequestFulfillmentService fulfillment,
    IOptions<VnPayOptions> config,
    VnPayQueryClient query,
    IContractEmailProtector protector,
    TimeProvider clock,
    INotificationWriter? notifications = null)
{
    public bool IsExpiredCheckout(string provider, DateTimeOffset? expiresAt)
        => provider == "VNPAY_SANDBOX" && expiresAt <= clock.GetUtcNow();

    private const string ManualSettlement = "MANUAL_FINAL_PAYMENT";

    public static bool IsTerminalProviderEvidence(string? responseCode, string? transactionStatus, bool providerCollected) =>
        responseCode == "00" && (
            (transactionStatus == "00" && providerCollected)
            || transactionStatus is "02" or "04" or "06" or "07" or "09");

    private static bool IsTerminalManualSettlementLog(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("settlement", out var settlement)
            || settlement.ValueKind != JsonValueKind.String
            || settlement.GetString() != ManualSettlement)
        {
            return false;
        }

        var responseCode = root.TryGetProperty("response", out var responseProp)
            && responseProp.ValueKind == JsonValueKind.String
            ? responseProp.GetString()
            : null;
        var transactionStatus = root.TryGetProperty("status", out var statusProp)
            && statusProp.ValueKind == JsonValueKind.String
            ? statusProp.GetString()
            : null;
        var providerCollected = root.TryGetProperty("providerCollected", out var collectedProp)
            && collectedProp.ValueKind == JsonValueKind.True;

        return IsTerminalProviderEvidence(responseCode, transactionStatus, providerCollected);
    }

    public sealed record ProviderEvent(long PaymentId, string Source, string ResponseCode, string TransactionStatus,
        bool ProviderCollected, decimal Amount, string? ProviderReference, DateTimeOffset? ProviderPaidAt, DateTimeOffset ReceivedAt);

    public async Task<IReadOnlyList<ProviderEvent>> ReadManualSettlementEvents(long contract, CancellationToken ct)
    {
        var logs = await db.PaymentCallbackLogs.AsNoTracking()
            .Where(l => l.PaymentTransaction!.ContractId == contract && l.IsSignatureValid &&
                l.ProcessingStatus == PaymentCallbackProcessingStatus.Processed &&
                l.RawPayload.RootElement.GetProperty("settlement").GetString() == ManualSettlement)
            .OrderByDescending(l => l.Id).ToListAsync(ct);
        return ProjectProviderEvents(logs);
    }

    public async Task<IReadOnlyList<ProviderEvent>> ReadManualSettlementEventsForRequest(long requestId, CancellationToken ct)
    {
        var logs = await db.PaymentCallbackLogs.AsNoTracking()
            .Where(l => l.PaymentTransaction!.RequestId == requestId && l.PaymentTransaction.ContractId == null && l.IsSignatureValid &&
                l.ProcessingStatus == PaymentCallbackProcessingStatus.Processed &&
                l.RawPayload.RootElement.GetProperty("settlement").GetString() == ManualSettlement)
            .OrderByDescending(l => l.Id).ToListAsync(ct);
        return ProjectProviderEvents(logs);
    }

    private static IReadOnlyList<ProviderEvent> ProjectProviderEvents(IReadOnlyList<PaymentCallbackLog> logs)
        => logs.Select(l =>
        {
            var data = l.RawPayload.RootElement;
            var paidAt = data.GetProperty("providerPaidAt");
            return new ProviderEvent(l.PaymentTransactionId!.Value, l.CallbackType == PaymentCallbackType.Ipn ? "IPN" : "QueryDR",
                data.GetProperty("response").GetString()!, data.GetProperty("status").GetString()!,
                data.GetProperty("providerCollected").GetBoolean(), data.GetProperty("amount").GetDecimal(),
                data.GetProperty("providerNo").GetString(), paidAt.ValueKind == JsonValueKind.Null ? null : paidAt.GetDateTimeOffset(), l.ReceivedAt);
        }).ToArray();

    // Public grants contain either the current contract identity or the framework agreement identity, plus the Admin who initiated collection.
    // Every use also checks current fulfillment under the same locks as a manual receipt.
    public sealed record Grant(long Root, long? Contract, long RequestedBy, long? FrameworkAgreementId = null);
    public string LinkToken(Grant grant)=>protector.Protect("LOG34:"+JsonSerializer.Serialize(grant));
    public Grant? Parse(string? token)
    {
        if(string.IsNullOrEmpty(token)||token.Length>4096)return null;
        try{var value=protector.Unprotect(token);return value.StartsWith("LOG34:",StringComparison.Ordinal)?JsonSerializer.Deserialize<Grant>(value[6..]):null;}
        catch(Exception ex) when(ex is System.Security.Cryptography.CryptographicException or FormatException or JsonException or ContractUnavailableException){return null;}
    }
    internal static IQueryable<PaymentTransaction> ValidReceipts(IQueryable<PaymentTransaction> payments) =>
        payments.Where(p => p.Status == PaymentStatus.Success && p.AmountComparisonStatus == AmountComparisonStatus.Exact
            && p.PaidAmount == p.ExpectedAmount && p.PaidAt != null && p.PaidAmount > 0
            && (p.Provider == "MANUAL" && p.ConfirmedByAccountId != null
                || p.ProviderReference != null && p.ProviderReference.Trim() != ""));

    public Task<decimal?> Paid(long contract, CancellationToken ct, PaymentPurpose? purpose = null) =>
        ValidReceipts(db.PaymentTransactions)
            .Where(p => p.ContractId == contract && (purpose == null || p.Purpose == purpose))
            .SumAsync(p => p.PaidAmount, ct);

    public Task<decimal?> PaidForRequest(long requestId, CancellationToken ct) =>
        ValidReceipts(db.PaymentTransactions)
            .Where(p => p.RequestId == requestId && p.ContractId == null && p.Purpose == PaymentPurpose.FinalPayment)
            .SumAsync(p => p.PaidAmount, ct);

    private static bool IsConcurrencySqlError(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException { SqlState: "55P03" or "40P01" or "40001" })
            {
                return true;
            }
        }
        return false;
    }

    public const string UnsupportedAmountMessage =
        "VNPay Sandbox hỗ trợ khoản thu từ 5.000 đến 1.000.000.000 VND nguyên.";

    public static bool SupportsAmount(decimal amount) =>
        amount is >= 5_000m and <= 1_000_000_000m && amount == decimal.Truncate(amount);

    public async Task<string> Begin(Grant grant, string ip, CancellationToken ct)
    {
        var opt = config.Value;
        if (!opt.IsReady) throw new ConflictException("VNPay chưa được cấu hình.");
        try
        {
            return await BeginCore(grant, ip, opt, ct);
        }
        catch (Exception ex) when (IsConcurrencySqlError(ex))
        {
            db.ChangeTracker.Clear();
            throw new ConflictException("Khoản thanh toán đang được xử lý đồng thời. Vui lòng thử lại.", ex);
        }
    }

    private async Task<string> BeginCore(Grant grant, string ip, VnPayOptions opt, CancellationToken ct)
    {
        var isContractGrant = grant.Contract.HasValue && !grant.FrameworkAgreementId.HasValue;
        var isFrameworkGrant = !grant.Contract.HasValue && grant.FrameworkAgreementId.HasValue;
        if (!isContractGrant && !isFrameworkGrant)
            throw new ConflictException("Liên kết thanh toán không hợp lệ.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var e = await fulfillment.ReadForUpdateAsync(grant.Root, ct);
        if (e.RootRequestId != grant.Root || !e.CanAssessFinalCollection)
            throw new ConflictException("Hồ sơ không còn mở thu.");

        decimal amount;
        PaymentTransaction? old;
        if (isContractGrant)
        {
            var contractId = grant.Contract!.Value;
            if (e.CurrentContractId != contractId)
                throw new ConflictException("Hồ sơ không còn mở thu.");
            var total = await db.Contracts.Where(c => c.Id == contractId).Select(c => c.TotalAmount).SingleAsync(ct);
            amount = total - (await Paid(contractId, ct) ?? 0);
            old = await db.PaymentTransactions
                .Where(p => p.ContractId == contractId && p.Purpose == PaymentPurpose.FinalPayment && p.Status != PaymentStatus.Failed)
                .OrderByDescending(p => p.Id)
                .FirstOrDefaultAsync(ct);
        }
        else
        {
            var faId = grant.FrameworkAgreementId!.Value;
            if (e.CurrentContractId != null || !e.FrameworkSettlementReady || e.FrameworkAgreementId != faId || e.AgreedTotalAmount is not { } agreedTotal)
                throw new ConflictException("Hồ sơ hợp đồng nguyên tắc không còn mở thu.");
            amount = agreedTotal - (await PaidForRequest(grant.Root, ct) ?? 0);
            old = await db.PaymentTransactions
                .Where(p => p.RequestId == grant.Root && p.ContractId == null && p.Purpose == PaymentPurpose.FinalPayment && p.Status != PaymentStatus.Failed)
                .OrderByDescending(p => p.Id)
                .FirstOrDefaultAsync(ct);
        }

        var now = clock.GetUtcNow();
        if (old != null)
        {
            if (old.Status == PaymentStatus.Pending && old.ExpectedAmount == amount && old.GatewayExpiresAt > now && old.PaymentUrl != null &&
                VnPayProtocol.MatchesStoredPaymentUrl(old.PaymentUrl, opt, old.MerchantReference!, amount, old.GatewayCreatedAt!.Value, old.GatewayExpiresAt.Value))
                return old.PaymentUrl;
            throw new ConflictException("Khoản cuối đã thu hoặc đang chờ đối soát.");
        }
        if (amount <= 0) throw new ConflictException("Không còn tiền phải thu.");
        if (!SupportsAmount(amount))
            throw new ConflictException(UnsupportedAmountMessage);
        if (!System.Net.IPAddress.TryParse(ip, out _))
            throw new ConflictException("Không xác định được địa chỉ mạng cho giao dịch VNPay.");
        var reference = "F34" + Guid.NewGuid().ToString("N");
        var expires = now.AddMinutes(15);
        var url = VnPayProtocol.PaymentUrl(opt, reference, amount, now, expires, ip);
        db.PaymentTransactions.Add(new()
        {
            ContractId = isContractGrant ? grant.Contract : null,
            RequestId = isFrameworkGrant ? grant.Root : null,
            Purpose = PaymentPurpose.FinalPayment,
            Provider = "VNPAY_SANDBOX",
            ExpectedAmount = amount,
            MerchantReference = reference,
            GatewayCreatedAt = now,
            GatewayExpiresAt = expires,
            GatewayIp = ip,
            PaymentUrl = url,
            CollectionRequestedBy = grant.RequestedBy
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return url;
    }

    public async Task<PaymentStatus?> ReadReturnStatus(IReadOnlyDictionary<string,string> fields,CancellationToken ct)
    {
        var reference=fields.GetValueOrDefault("vnp_TxnRef");
        var options=config.Value;
        if(reference is null||!options.IsReady||!VnPayProtocol.Verify(fields,options.HashSecret)||
            fields.GetValueOrDefault("vnp_TmnCode")!=options.TmnCode)
            return null;

        var payment=await db.PaymentTransactions.AsNoTracking()
            .Where(p=>p.MerchantReference==reference&&p.Purpose==PaymentPurpose.FinalPayment&&p.Provider=="VNPAY_SANDBOX")
            .Select(p=>new{p.Status,p.ExpectedAmount,p.ProviderReference}).SingleOrDefaultAsync(ct);
        if(payment is null||!VnPayProtocol.MatchesPayment(fields,options,reference,payment.ExpectedAmount))
            return null;
        if(payment.Status==PaymentStatus.Success&&payment.ProviderReference!=fields.GetValueOrDefault("vnp_TransactionNo"))
            return null;
        return payment.Status;
    }
    public async Task Reconcile(long contract,CancellationToken ct)
    {
        var pending=await db.PaymentTransactions.AsNoTracking().Where(p=>p.ContractId==contract&&p.Purpose==PaymentPurpose.FinalPayment&&p.Status==PaymentStatus.Pending)
            .Select(p=>new{p.MerchantReference,p.GatewayCreatedAt}).SingleOrDefaultAsync(ct);
        await ReconcilePendingAsync(pending?.MerchantReference, pending?.GatewayCreatedAt, pending != null, ct);
    }

    public async Task ReconcileForRequest(long requestId, CancellationToken ct)
    {
        var pending = await db.PaymentTransactions.AsNoTracking()
            .Where(p => p.RequestId == requestId
                && p.ContractId == null
                && p.Purpose == PaymentPurpose.FinalPayment
                && p.Status == PaymentStatus.Pending)
            .Select(p => new { p.MerchantReference, p.GatewayCreatedAt })
            .SingleOrDefaultAsync(ct);
        if (pending != null)
        {
            await ReconcilePendingAsync(pending.MerchantReference, pending.GatewayCreatedAt, true, ct);
            return;
        }

        var hasManualSuccess = await db.PaymentTransactions.AsNoTracking()
            .AnyAsync(p => p.RequestId == requestId
                && p.ContractId == null
                && p.Purpose == PaymentPurpose.FinalPayment
                && p.Provider == "MANUAL"
                && p.Status == PaymentStatus.Success, ct);
        if (!hasManualSuccess)
        {
            return;
        }

        var reconciledIds = (await db.PaymentCallbackLogs.AsNoTracking()
            .Where(l => l.PaymentTransaction!.RequestId == requestId
                && l.PaymentTransaction.ContractId == null
                && l.CallbackType == PaymentCallbackType.QueryDr
                && l.IsSignatureValid
                && l.ProcessingStatus == PaymentCallbackProcessingStatus.Processed)
            .Select(l => new { l.PaymentTransactionId, l.RawPayload })
            .ToListAsync(ct))
            .Where(l => l.PaymentTransactionId.HasValue
                && IsTerminalManualSettlementLog(l.RawPayload.RootElement))
            .Select(l => l.PaymentTransactionId!.Value)
            .ToHashSet();

        long afterId = 0;
        var failures = 0;
        while (true)
        {
            var batch = await db.PaymentTransactions.AsNoTracking()
                .Where(p => p.RequestId == requestId
                    && p.ContractId == null
                    && p.Purpose == PaymentPurpose.FinalPayment
                    && p.Provider == "VNPAY_SANDBOX"
                    && p.Status == PaymentStatus.Expired
                    && p.MerchantReference != null
                    && p.GatewayCreatedAt != null
                    && p.Id > afterId)
                .OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.MerchantReference, p.GatewayCreatedAt })
                .Take(20)
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                break;
            }

            afterId = batch[^1].Id;
            foreach (var attempt in batch)
            {
                if (reconciledIds.Contains(attempt.Id))
                {
                    continue;
                }

                try
                {
                    await ReconcilePendingAsync(attempt.MerchantReference, attempt.GatewayCreatedAt, true, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failures++;
                    db.ChangeTracker.Clear();
                }
            }

            if (batch.Count < 20)
            {
                break;
            }
        }

        if (failures > 0)
        {
            throw new ConflictException(
                $"Có {failures} giao dịch VNPay chưa đối soát xong. Các giao dịch khác đã được kiểm tra; vui lòng thử lại.");
        }
    }

    private async Task ReconcilePendingAsync(string? merchantReference, DateTimeOffset? gatewayCreatedAt, bool exists, CancellationToken ct)
    {
        if (!exists) return;
        if (merchantReference == null || gatewayCreatedAt == null) throw new ConflictException("Thiếu thông tin đối soát.");
        var result = await query.QueryAsync(merchantReference, gatewayCreatedAt.Value, ct);
        if (result.GetValueOrDefault("vnp_TxnRef") != merchantReference) throw new ConflictException("Sai mã giao dịch đối soát.");
        var reply = await Apply(result, true, ct);
        if (reply.RspCode is not ("00" or "02")) throw new ConflictException("Chưa xác định được kết quả VNPay.");
        db.ChangeTracker.Clear();
    }

    public async Task<DepositCallbackResult> Apply(IReadOnlyDictionary<string, string> f, bool queried, CancellationToken ct)
    {
        try
        {
            return await ApplyCore(f, queried, ct);
        }
        catch (Exception ex) when (IsConcurrencySqlError(ex))
        {
            db.ChangeTracker.Clear();
            return new("99", "Requires reconciliation");
        }
    }

    private async Task<DepositCallbackResult> ApplyCore(IReadOnlyDictionary<string, string> f, bool queried, CancellationToken ct)
    {
        var o = config.Value;
        var reference = f.GetValueOrDefault("vnp_TxnRef");
        if (!o.IsReady || reference == null || !reference.StartsWith("F34", StringComparison.Ordinal) ||
            !(queried ? VnPayProtocol.VerifyQueryResponse(f, o.HashSecret) : VnPayProtocol.Verify(f, o.HashSecret)))
            return new("97", "Invalid signature");
        if (f.GetValueOrDefault("vnp_TmnCode") != o.TmnCode || queried && !VnPayProtocol.IsQueryPaymentResponse(f))
            return new("97", "Invalid merchant or command");

        var identity = await db.PaymentTransactions.AsNoTracking()
            .Where(p => p.MerchantReference == reference && p.Purpose == PaymentPurpose.FinalPayment && p.Provider == "VNPAY_SANDBOX"
                && ((p.ContractId != null && p.RequestId == null) || (p.ContractId == null && p.RequestId != null)))
            .Select(p => new
            {
                p.Id,
                p.ContractId,
                p.RequestId,
                ContractRequestId = p.Contract != null ? (long?)p.Contract.RequestId : null
            })
            .SingleOrDefaultAsync(ct);
        if (identity == null) return new("01", "Order not found");
        var rootRequestId = identity.ContractRequestId ?? identity.RequestId!.Value;
        var isFramework = identity.RequestId.HasValue && !identity.ContractId.HasValue;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var e = await fulfillment.ReadForUpdateAsync(rootRequestId, ct);
        // Fail-fast NOWAIT on the payment row after holding the root lock (prevents wait-for cycle with direct payment-first SQL locks).
        var p = await db.PaymentTransactions
            .FromSqlInterpolated($"SELECT * FROM public.payment_transactions WHERE payment_transaction_id={identity.Id} FOR UPDATE NOWAIT")
            .SingleAsync(ct);
        if (!long.TryParse(f.GetValueOrDefault("vnp_Amount"), NumberStyles.None, CultureInfo.InvariantCulture, out var minor) || p.ExpectedAmount * 100 != minor)
            return new("04", "Invalid amount");
        var response = f.GetValueOrDefault("vnp_ResponseCode");
        var status = f.GetValueOrDefault("vnp_TransactionStatus");
        var providerNo = f.GetValueOrDefault("vnp_TransactionNo");
        if (p.Status == PaymentStatus.Success)
            return response == "00" && status == "00" && p.ProviderReference == providerNo ? new("02", "Order already confirmed") : new("99", "Requires reconciliation");

        var hasManualSuccess = isFramework
            ? await db.PaymentTransactions.AnyAsync(t => t.RequestId == p.RequestId && t.ContractId == null &&
                t.Purpose == PaymentPurpose.FinalPayment && t.Provider == "MANUAL" && t.Status == PaymentStatus.Success, ct)
            : await db.PaymentTransactions.AnyAsync(t => t.ContractId == p.ContractId &&
                t.Purpose == PaymentPurpose.FinalPayment && t.Provider == "MANUAL" && t.Status == PaymentStatus.Success, ct);
        if (e.RootStatus == "CLOSED" && hasManualSuccess)
        {
            var acknowledgement = await RecordAfterManualSettlement(p, f, queried, ct);
            await tx.CommitAsync(ct);
            return acknowledgement;
        }

        var targetMatches = isFramework
            ? e.CurrentContractId == null && e.RootRequestId == p.RequestId && e.FrameworkSettlementReady
            : e.CurrentContractId == p.ContractId && e.RootRequestId == rootRequestId;
        if (p.Status != PaymentStatus.Pending || !targetMatches)
        {
            if (response == "00" && status == "00")
            {
                var callbackType = queried ? PaymentCallbackType.QueryDr : PaymentCallbackType.Ipn;
                var eventKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(VnPayProtocol.Canonical(f))));
                if (!await db.PaymentCallbackLogs.AnyAsync(l => l.CallbackType == callbackType && l.ProviderEventKey == eventKey, ct))
                {
                    db.PaymentCallbackLogs.Add(new()
                    {
                        PaymentTransactionId = p.Id,
                        CallbackType = callbackType,
                        ProviderEventKey = eventKey,
                        RawPayload = JsonSerializer.SerializeToDocument(new { reference, response, status, providerNo }),
                        IsSignatureValid = true,
                        ReceivedAt = clock.GetUtcNow(),
                        ProcessedAt = clock.GetUtcNow(),
                        ProcessingStatus = PaymentCallbackProcessingStatus.Rejected,
                        ErrorMessage = "VNPay báo đã thu, nhưng hồ sơ hoặc giao dịch đã đổi. Cần đối soát."
                    });
                    await db.SaveChangesAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            return new("99", "Requires reconciliation");
        }
        if (response == "00" && status == "00")
        {
            if (!e.CanAssessFinalCollection || string.IsNullOrWhiteSpace(providerNo) || p.CollectionRequestedBy == null ||
                !DateTime.TryParseExact(f.GetValueOrDefault("vnp_PayDate"), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return new("99", "Requires reconciliation");
            var amount = isFramework
                ? (e.AgreedTotalAmount ?? 0m) - (await PaidForRequest(p.RequestId!.Value, ct) ?? 0)
                : await db.Contracts.Where(c => c.Id == p.ContractId).Select(c => c.TotalAmount).SingleAsync(ct) - (await Paid(p.ContractId!.Value, ct) ?? 0);
            if (amount != p.ExpectedAmount) return new("04", "Outstanding amount changed");
            var paidAt = new DateTimeOffset(date, TimeSpan.FromHours(7)).ToUniversalTime();
            if (paidAt < p.GatewayCreatedAt?.AddSeconds(-1) || paidAt > p.GatewayExpiresAt) return new("99", "Invalid payment time");
            p.Status = PaymentStatus.Success;
            p.PaidAmount = p.ExpectedAmount;
            p.PaidAt = paidAt;
            p.ProviderReference = providerNo;
            p.AmountComparisonStatus = AmountComparisonStatus.Exact;

            var writer = notifications ?? new NotificationWriter(db, clock);
            var targetType = isFramework ? "TRANSPORT_REQUEST" : "CONTRACT";
            var targetId = isFramework ? p.RequestId!.Value : p.ContractId!.Value;
            var amountText = (p.PaidAmount ?? p.ExpectedAmount).ToString("N0", CultureInfo.GetCultureInfo("vi-VN"));
            await writer.AddForActiveAdminsAsync(
                NotificationType.Payment,
                isFramework ? "Đã hoàn tất thanh toán cuối (Khách quen)" : "Đã hoàn tất thanh toán cuối (VNPay)",
                $"Đã ghi nhận thanh toán cuối {amountText} đ qua VNPay.",
                targetType,
                targetId,
                ct);
        }
        // A failed attempt can still have a live checkout URL. Require a signed terminal query after expiry.
        else if (queried && response == "00" && status == "02" && p.GatewayExpiresAt <= clock.GetUtcNow())
        {
            p.Status = PaymentStatus.Failed;
            p.FailureCode = status;
            p.FailureMessage = "VNPay xác nhận giao dịch lỗi.";
        }
        else return new("99", "Requires reconciliation");
        db.PaymentCallbackLogs.Add(new()
        {
            PaymentTransactionId = p.Id,
            CallbackType = queried ? PaymentCallbackType.QueryDr : PaymentCallbackType.Ipn,
            ProviderEventKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(reference + "|" + response + "|" + status))),
            RawPayload = JsonSerializer.SerializeToDocument(new { reference, response, status }),
            IsSignatureValid = true,
            ReceivedAt = clock.GetUtcNow(),
            ProcessedAt = clock.GetUtcNow(),
            ProcessingStatus = PaymentCallbackProcessingStatus.Processed
        });
        await db.SaveChangesAsync(ct);
        if (p.Status == PaymentStatus.Success)
            await fulfillment.CloseAfterVerifiedGatewayPaymentAsync(rootRequestId, e.RootRowVersion, e.Basis, p.Id, ct);
        await tx.CommitAsync(ct);
        return new("00", "Confirm Success");
    }

    private async Task<DepositCallbackResult> RecordAfterManualSettlement(PaymentTransaction payment,
        IReadOnlyDictionary<string,string> fields, bool queried, CancellationToken ct)
    {
        var reference = fields.GetValueOrDefault("vnp_TxnRef");
        var response = fields.GetValueOrDefault("vnp_ResponseCode");
        var status = fields.GetValueOrDefault("vnp_TransactionStatus");
        var providerNo = fields.GetValueOrDefault("vnp_TransactionNo");
        if (response is not { Length: 2 } || !response.All(char.IsAsciiDigit) ||
            status is not { Length: 2 } || !status.All(char.IsAsciiDigit))
            return new("99", "Requires reconciliation");
        var reportedSuccess = response == "00" && status == "00";
        var providerCollected = reportedSuccess && !string.IsNullOrWhiteSpace(providerNo);
        if (reportedSuccess && !providerCollected) return new("99", "Missing provider transaction number");

        var source = queried ? PaymentCallbackType.QueryDr : PaymentCallbackType.Ipn;
        var eventKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { settlement = ManualSettlement, reference, response, status, providerNo })));
        if (await db.PaymentCallbackLogs.AnyAsync(l => l.CallbackType == source && l.ProviderEventKey == eventKey, ct))
            return new("02", "Order already confirmed");

        DateTimeOffset? providerPaidAt = null;
        if (providerCollected && DateTime.TryParseExact(fields.GetValueOrDefault("vnp_PayDate"), "yyyyMMddHHmmss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            providerPaidAt = new DateTimeOffset(date, TimeSpan.FromHours(7)).ToUniversalTime();
        var receivedAt = clock.GetUtcNow();
        // Provider evidence can show an additional collection. The existing manual receipt owns the settlement.
        db.PaymentCallbackLogs.Add(new()
        {
            PaymentTransactionId = payment.Id, CallbackType = source, ProviderEventKey = eventKey,
            RawPayload = JsonSerializer.SerializeToDocument(new { settlement = ManualSettlement, reference, response, status,
                providerNo, providerCollected, amount = payment.ExpectedAmount, providerPaidAt }),
            IsSignatureValid = true, ReceivedAt = receivedAt, ProcessedAt = receivedAt,
            ProcessingStatus = PaymentCallbackProcessingStatus.Processed
        });
        await db.SaveChangesAsync(ct);
        return new("00", "Confirm Success");
    }
}
