using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Quotations;

public sealed class QuotationRevisionService(LogisticsDbContext db, IQuotationDraftService drafts,
    IContractPriceRevisionGuard withdrawal) : IQuotationRevisionService
{
    public async Task<QuotationRevisionContext> ContextAsync(long id, CancellationToken ct)
    {
        try { return await ReadContextAsync(id, ct); }
        catch (Npgsql.PostgresException e) when (e.SqlState is "42P01" or "42703")
        {
            throw new QuotationDeliveryUnavailableException("Schema nền hợp đồng chưa đồng bộ; cần kiểm tra migration trước khi sửa giá hợp đồng chờ ký.");
        }
    }

    private async Task<QuotationRevisionContext> ReadContextAsync(long id, CancellationToken ct)
    {
        var quote = await db.Quotations.AsNoTracking().SingleOrDefaultAsync(q => q.Id == id, ct)
            ?? throw new NotFoundException("Không tìm thấy báo giá.");
        if (quote.Status != QuotationStatus.Accepted)
        {
            var blocked = await db.Quotations.AnyAsync(q => q.RequestId == quote.RequestId && q.Status == QuotationStatus.Accepted, ct)
                ||await db.Contracts.AnyAsync(c=>c.RequestId==quote.RequestId&&(c.Status==ContractStatus.Active||c.AcceptedAt!=null),ct);
            return new(id, quote.RowVersion, !blocked, null, null, blocked ? "Yêu cầu đã có bản ACCEPTED; cần xử lý đúng hợp đồng hiện hành."
                : "Lưu bản chỉnh sửa tạo nháp mới; chưa vô hiệu bản báo giá đã gửi.");
        }
        var pointer = await db.CurrentContractRecords.AsNoTracking().SingleOrDefaultAsync(p => p.RequestId == quote.RequestId, ct);
        var contracts = await db.Contracts.AsNoTracking().Where(c => c.RequestId == quote.RequestId).ToArrayAsync(ct);
        var current = contracts.SingleOrDefault(c => c.Id == pointer?.ContractId);
        var can = current is not null && current.QuotationId == id && current.Status == ContractStatus.PendingConfirmation
            && !current.AcceptedAt.HasValue && !contracts.Any(c => c.Status == ContractStatus.Active || c.AcceptedAt.HasValue)
            && !await db.ContractSigningRecordRecords.AnyAsync(r => r.ContractId == current.Id, ct);
        return new(id, quote.RowVersion, can, can ? current!.Id : null, can ? current!.RowVersion : null,
            can ? "Lưu nháp sửa giá sẽ ngừng hợp đồng đang chờ ký và bản báo giá cũ trong cùng transaction. Hủy form không đổi dữ liệu."
                : "Không thể sửa giá: hợp đồng ACTIVE, đã ghi nhận ký hoặc bản hiện hành chưa xác định. Không tự thay dữ liệu cũ.");
    }

    public async Task<QuotationDetailResponse> CreateAsync(long id, long actor, CreateQuotationRevisionRequest input, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Revision requires the command transaction.");
        var calculation = QuotationAmountCalculator.Calculate(input);
        if (calculation.Errors.Count != 0) throw new ValidationException(calculation.Errors);
        var requestId = await db.Quotations.AsNoTracking().Where(q => q.Id == id).Select(q => (long?)q.RequestId).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("Không tìm thấy báo giá.");
        await db.TransportRequests.FromSqlInterpolated($"SELECT * FROM public.transport_requests WHERE request_id={requestId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        var quote = await db.Quotations.FromSqlInterpolated($"SELECT * FROM public.quotations WHERE quotation_id={id} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        if (input.RequestId != requestId || input.SourceRowVersion != quote.RowVersion)
            throw new ConflictException("Báo giá nguồn đã thay đổi; tải lại trước khi tạo bản chỉnh sửa.");
        if (quote.RoutePriceBasisJson is not null && !input.UseRoutePricing)
            throw new ConflictException("Bản chỉnh sửa cần tính lại cước theo bảng giá.");
        var context = await ContextAsync(id, ct);
        if (!context.CanRevise || input.PendingContractId != context.PendingContractId || input.ContractRowVersion != context.ContractRowVersion)
            throw new ConflictException(context.Notice);
        if (context.PendingContractId.HasValue)
            await withdrawal.WithdrawPendingAsync(requestId, context.PendingContractId.Value, context.ContractRowVersion!.Value, actor, ct);
        return await drafts.CreateAsync(new CreateQuotationDraftRequest { RequestId = requestId, PricingRuleId = input.PricingRuleId,
            ValidUntil = input.ValidUntil, Items = input.Items, DiscountAmount = input.DiscountAmount,
            UseRoutePricing = input.UseRoutePricing, RoutePricingReceipt = input.RoutePricingReceipt }, ct);
    }
}
