using System.Security.Cryptography;
using System.Text;
using Logistics.Application.Contracts;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Contracts;

// A stable public link is issued for email. Reading the link never creates a VNPay transaction.
public sealed class ContractDepositGateway(LogisticsDbContext db, IContractEmailProtector protector,
    IOptions<ContractEmailOptions> emailOptions, TimeProvider clock) : IContractDepositGateway
{
    public static bool ValidToken(string? token) => token is { Length: 43 }
        && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    public static string Hash(string token) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    public async Task<Logistics.Application.Contracts.ContractDepositLink> GetOrCreateAsync(long contractId, CancellationToken ct)
    {
        var requestId = await db.Contracts.AsNoTracking().Where(c => c.Id == contractId)
            .Select(c => c.RequestId).SingleOrDefaultAsync(ct);
        if (requestId <= 0) throw new ContractUnavailableException("Hợp đồng không tồn tại.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM public.transport_requests WHERE request_id={requestId} FOR UPDATE", ct);
        var contract = await db.Contracts.FromSqlInterpolated(
            $"SELECT * FROM public.contracts WHERE contract_id={contractId} FOR UPDATE").AsNoTracking().SingleAsync(ct);
        if (contract.Status != ContractStatus.Active || contract.AcceptedAt is null)
            throw new ContractUnavailableException("Hợp đồng chưa hiệu lực để phát link cọc.");
        var existing = await db.ContractDepositLinks.AsNoTracking().SingleOrDefaultAsync(x => x.ContractId == contractId, ct);
        string token;
        string url;
        if (existing is null)
        {
            var origin = emailOptions.Value.PaymentPublicOrigin;
            if (!ContractEmailPolicy.IsPaymentUrl(origin)
                || !Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
                || !string.IsNullOrEmpty(originUri.Query))
                throw new ContractUnavailableException("Chưa cấu hình origin HTTPS của trang cọc.");
            token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            url = origin.TrimEnd('/') + "/deposit?token=" + Uri.EscapeDataString(token);
            db.ContractDepositLinks.Add(new Logistics.Domain.Entities.ContractDepositLink
            {
                ContractId = contractId, TokenHash = Hash(token), ProtectedToken = protector.Protect(token),
                ProtectedUrl = protector.Protect(url),
                CreatedAt = clock.GetUtcNow()
            });
            await db.SaveChangesAsync(ct);
        }
        else
        {
            token = protector.Unprotect(existing.ProtectedToken);
            url = protector.Unprotect(existing.ProtectedUrl);
        }
        await tx.CommitAsync(ct);
        if (!ValidToken(token) || (existing is not null && Hash(token) != existing.TokenHash.Trim()))
            throw new ContractUnavailableException("Link cọc đã lưu không hợp lệ; cần đối soát keyring.");
        if (!ContractEmailPolicy.IsPaymentUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || !parsed.AbsolutePath.EndsWith("/deposit", StringComparison.Ordinal)
            || !string.Equals(parsed.Query, "?token=" + token, StringComparison.Ordinal))
            throw new ContractUnavailableException("URL cọc đã lưu không hợp lệ; cần đối soát keyring.");
        return new(contractId, url);
    }

    public async Task<ContractDepositState> ReadAsync(long contractId, CancellationToken ct)
    {
        var contract = await db.Contracts.AsNoTracking().SingleOrDefaultAsync(c => c.Id == contractId, ct)
            ?? throw new ContractUnavailableException("Hợp đồng không tồn tại.");
        var paid = await db.PaymentTransactions.AsNoTracking().Where(p => p.ContractId == contractId
                && p.Purpose == PaymentPurpose.Deposit && p.Status == PaymentStatus.Success)
            .Select(p => (DateTimeOffset?)p.PaidAt).SingleOrDefaultAsync(ct);
        var pending = await db.PaymentTransactions.AsNoTracking().Where(p => p.ContractId == contractId
            && p.Purpose == PaymentPurpose.Deposit && p.Status == PaymentStatus.Pending)
            .Select(p => new { p.GatewayExpiresAt }).SingleOrDefaultAsync(ct);
        var hasPending = pending is not null;
        var state = paid is not null ? "PAID" : hasPending
            ? pending!.GatewayExpiresAt > clock.GetUtcNow() ? "PROCESSING" : "VERIFYING"
            : contract.Status == ContractStatus.ExpiredUnpaidDeposit
              || contract.DepositDueAt is not null && clock.GetUtcNow() >= contract.DepositDueAt ? "EXPIRED"
            : contract.SentAt is null ? "WAITING_EMAIL" : "AWAITING_PAYMENT";
        return new(contractId, state, contract.DepositDueAt, paid, hasPending);
    }

    public async Task<long?> ResolveAsync(string? token, CancellationToken ct)
    {
        if (!ValidToken(token)) return null;
        return await db.ContractDepositLinks.AsNoTracking().Where(x => x.TokenHash == Hash(token!))
            .Select(x => (long?)x.ContractId).SingleOrDefaultAsync(ct);
    }
}
