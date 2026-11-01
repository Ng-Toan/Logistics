using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Contracts;

public sealed class ContractPriceRevisionGuard(LogisticsDbContext db, TimeProvider clock) : IContractPriceRevisionGuard
{
    public async Task WithdrawPendingAsync(long requestId, long contractId, long rowVersion,
        long authenticatedAdminId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Cần transaction chung cho ngừng bản cũ và tạo nháp báo giá mới.");
        if (!await db.Accounts.AnyAsync(a => a.Id == authenticatedAdminId && a.Role == AccountRole.Admin && a.Status == AccountStatus.Active, ct))
            throw new UnauthorizedAccessException();
        await db.TransportRequests.FromSqlInterpolated($"SELECT * FROM public.transport_requests WHERE request_id={requestId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        var discovery = await db.Contracts.AsNoTracking().SingleOrDefaultAsync(c => c.Id == contractId && c.RequestId == requestId, ct)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng của yêu cầu.");
        var quotation = await db.Quotations.FromSqlInterpolated($"SELECT * FROM public.quotations WHERE quotation_id={discovery.QuotationId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        var contract = await db.Contracts.FromSqlInterpolated($"SELECT * FROM public.contracts WHERE contract_id={contractId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        var pointer = await db.CurrentContractRecords.FromSqlInterpolated($"SELECT * FROM public.current_contracts WHERE request_id={requestId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (pointer?.ContractId != contract.Id || contract.RowVersion != rowVersion
            || contract.Status != ContractStatus.PendingConfirmation || quotation.Status != QuotationStatus.Accepted
            || contract.AcceptedAt.HasValue || await db.ContractSigningRecordRecords.AnyAsync(r => r.ContractId == contractId, ct)
            || contract.QuotationId != quotation.Id || quotation.RequestId != requestId
            || await db.Contracts.AnyAsync(c => c.RequestId == requestId && (c.Status == ContractStatus.Active || c.AcceptedAt != null), ct))
            throw new ConflictException("Chỉ ngừng đúng bản hiện hành đang chờ ký; ACTIVE/dữ liệu cũ mơ hồ hoặc phiên bản cũ phải bị chặn.");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='SUPERSEDED' WHERE contract_id={contractId}", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM public.current_contracts WHERE request_id={requestId} AND contract_id={contractId}", ct);
        // Preserve response/token/payment/audit identities. The accepted response remains
        // durable history; the superseded quote is no longer a basis for a new contract.
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.quotations SET status='SUPERSEDED' WHERE quotation_id={quotation.Id}", ct);
        db.AuditLogs.Add(new AuditLog { ActorAccountId = authenticatedAdminId, ActorType = AuditActorType.Admin,
            Action = "CONTRACT_WITHDRAWN_FOR_PRICE_REVISION", EntityType = "CONTRACT", EntityId = contractId,
            Description = "Ngừng hợp đồng chờ ký và tạo báo giá chỉnh sửa trong cùng transaction.",
            Reason = "Ngừng bản chờ ký để lập báo giá phiên bản mới.", CreatedAt = clock.GetUtcNow() });
        await db.SaveChangesAsync(ct);
    }
}
