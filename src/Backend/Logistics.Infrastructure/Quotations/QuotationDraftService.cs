using System.Data;
using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Infrastructure.Staff;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Quotations;

public sealed class QuotationDraftService(LogisticsDbContext db, IQuotationReadService read, TimeProvider clock, IStaffWorkflowActor? actor = null,
    QuotationPricingService? pricing = null, Logistics.Application.Settings.ISystemSettingsReader? settings = null)
    : IQuotationDraftService
{
    public async Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input, CancellationToken ct = default)
    {
        var calculated = QuotationAmountCalculator.Calculate(input);
        if (calculated.Errors.Count != 0) throw new ValidationException(calculated.Errors);
        var createdAt = clock.GetUtcNow();
        var configured = settings is null ? new Logistics.Contracts.Settings.SystemSettingsData() : await settings.ReadAsync(ct);
        var brandingJson = System.Text.Json.JsonSerializer.Serialize(Logistics.Contracts.Settings.DocumentBranding.From(configured));
        var validUntil = input.ValidUntil ?? createdAt.AddDays(configured.DefaultQuotationValidityDays);
        if (validUntil <= createdAt) throw Field("ValidUntil", "Hạn hiệu lực của nháp mới phải sau thời điểm tạo.");
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct) : null;
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", ct);
            var request = await db.TransportRequests.FromSqlInterpolated(
                $"SELECT * FROM public.transport_requests WHERE request_id = {input.RequestId} FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            actor.RequireRequest(request);
            var eligibility = new QuotationDraftRules(clock).ValidateRequest(request);
            if (eligibility.Count != 0) throw new ValidationException(eligibility);
            await CheckCustomer(request!.CustomerId, ct);
            await CheckSigningHistory(request.Id, ct);
            if (await db.Quotations.AnyAsync(q => q.RequestId == input.RequestId && q.Status == QuotationStatus.Accepted, ct))
                throw Field("RequestId", "Yêu cầu đã có báo giá ACCEPTED. Cần command chuyển tiếp hợp đồng chờ ký trước khi sửa giá; không thay hợp đồng ACTIVE.");
            if (input.PricingRuleId.HasValue && !await db.PricingRules.AnyAsync(p => p.Id == input.PricingRuleId, ct))
                throw Field("PricingRuleId", "Không tìm thấy bảng giá tham khảo.");
            var prepared = await PreparePricingAsync(input, request, ct);
            var items = prepared?.Lines ?? input.Items;
            if (prepared is not null) calculated = CalculateGenerated(input, items);
            var routeJson = prepared?.BasisJson;
            // The existing PostgreSQL identity sequence reserves the real row ID, not Count + 1.
            // Explicit OVERRIDING SYSTEM VALUE consumes that reserved ID without a fake interim code.
            var id = await db.Database.SqlQueryRaw<long>(
                "SELECT nextval(pg_get_serial_sequence('public.quotations', 'quotation_id')) AS \"Value\"").SingleAsync(ct);
            var number = QuotationNumber.Format(id);
            // Request row lock serializes version allocation for this Request. SQL UNIQUE is the final guard.
            var last = await db.Quotations.Where(q => q.RequestId == input.RequestId)
                .Select(q => (int?)q.VersionNumber).MaxAsync(ct) ?? 0;
            if (last == int.MaxValue) throw new ConflictException("Số phiên bản báo giá đã vượt giới hạn.");
            var version = last + 1;
            var total = calculated.Total!.Value;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO public.quotations
                  (quotation_id, quotation_number, request_id, pricing_rule_id, version_number, status,
                   subtotal_amount, discount_amount, total_amount, valid_until, created_at, created_by_account_id, route_price_basis, document_branding)
                OVERRIDING SYSTEM VALUE
                VALUES ({id}, {number}, {input.RequestId}, {input.PricingRuleId}, {version}, 'DRAFT',
                        {total}, 0, {total}, {validUntil}, {createdAt}, {actor?.AccountId}, CAST({routeJson} AS jsonb), CAST({brandingJson} AS jsonb))
                """, ct);
            var amounts = calculated.Lines.ToDictionary(i => i.ClientKey, i => i.Amount);
            foreach (var row in items)
            {
                var item = new QuotationChargeItem { QuotationId = id };
                ApplyLine(item, row, amounts[row.ClientKey]);
                db.QuotationChargeItems.Add(item);
            }
            await db.SaveChangesAsync(ct);
            var result = await read.GetByIdAsync(id, ct);
            StaffScope.Audit(db, actor, clock.GetUtcNow(), "QUOTATION", id, "QUOTATION_DRAFT_CREATED",
                new { afterVersion = result.Quotation.RowVersion, afterStatus = result.Quotation.Status });
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return result;
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23514", ConstraintName: "ck_quote_charge_amount" })
        { throw new ConflictException("Chưa thể lưu do quy tắc tiền của máy chủ chưa đồng bộ. Cần quản trị viên kiểm tra cập nhật dữ liệu trước khi thử lại."); }
        catch (Npgsql.PostgresException e) when (e.SqlState is "23503" or "23505" or "55P03" or "40P01" or "40001")
        { throw new ConflictException("Không thể cấp mã/phiên bản do dữ liệu đồng thời hoặc mã đã tồn tại. Hãy tải lại."); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23503" or "23505" or "55P03" or "40P01" or "40001" })
        { throw new ConflictException("Dữ liệu hoặc tham chiếu báo giá đã thay đổi. Hãy tải lại."); }
    }

    public async Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input, CancellationToken ct = default)
    {
        var calculated = QuotationAmountCalculator.Calculate(input);
        if (calculated.Errors.Count != 0) throw new ValidationException(calculated.Errors);
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct) : null;
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", ct);
            var requestId = await db.Quotations.AsNoTracking().Where(q => q.Id == id).Select(q => (long?)q.RequestId)
                .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Không tìm thấy báo giá.");
            var request = await db.TransportRequests.FromSqlInterpolated(
                $"SELECT * FROM public.transport_requests WHERE request_id = {requestId} FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            var quote = await db.Quotations.FromSqlInterpolated(
                $"SELECT * FROM public.quotations WHERE quotation_id = {id} FOR UPDATE")
                .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Không tìm thấy báo giá.");
            await db.Entry(quote).ReloadAsync(ct);
            actor.RequireRequest(request);
            actor.RequireAuthor(quote.CreatedByAccountId);
            var beforeVersion = quote.RowVersion;
            var beforeReview = InternalReviewRules.Code(quote.InternalReviewStatus);
            QuotationDraftUpdatePlan.CheckHeader(quote, input);
            InternalReviewRules.PrepareEdit(quote);
            var eligibility = new QuotationDraftRules(clock).ValidateRequest(request);
            if (eligibility.Count != 0) throw new ValidationException(eligibility);
            await CheckCustomer(request!.CustomerId, ct);
            await CheckSigningHistory(requestId, ct);
            if (await db.Quotations.AnyAsync(q => q.RequestId == requestId && q.Status == QuotationStatus.Accepted, ct))
                throw Field("RequestId", "Yêu cầu đã có báo giá ACCEPTED. Cần chuyển tiếp hợp đồng chờ ký trước khi lưu sửa giá; không thay hợp đồng ACTIVE.");
            if (input.PricingRuleId.HasValue && !await db.PricingRules.AnyAsync(p => p.Id == input.PricingRuleId, ct))
                throw Field("PricingRuleId", "Không tìm thấy bảng giá tham khảo.");
            if (input.ValidUntil <= quote.CreatedAt)
                throw Field("ValidUntil", "Hạn hiệu lực phải sau thời điểm tạo báo giá.");
            if (quote.RoutePriceBasisJson is not null && !input.UseRoutePricing)
                throw Field("RoutePricingReceipt", "Báo giá theo tuyến phải tiếp tục dùng bảng giá. Hãy tính lại trên form.");
            var prepared = input.UseRoutePricing && input.RoutePricingReceipt is null && quote.RoutePriceBasisJson is not null
                ? await (pricing ?? throw new InvalidOperationException("Route pricing unavailable.")).PreserveSavedAsync(quote, request, input.Items, ct)
                : await PreparePricingAsync(input, request, ct);
            var items = prepared?.Lines ?? input.Items;
            if (prepared is not null) calculated = CalculateGenerated(input, items);
            var old = await db.QuotationChargeItems.Where(i => i.QuotationId == id).ToListAsync(ct);
            var byId = old.ToDictionary(i => i.Id);
            var plan = QuotationDraftUpdatePlan.Build(id, old, items);
            var correctedAfterReturn = QuotationResubmissionRules.ApplySavedEdit(quote, old, input, items,
                prepared is not null && !JsonNode.DeepEquals(JsonNode.Parse(quote.RoutePriceBasisJson ?? "null"), JsonNode.Parse(prepared.BasisJson)));

            quote.PricingRuleId = input.PricingRuleId;
            quote.RoutePriceBasisJson = prepared?.BasisJson;
            quote.ValidUntil = input.ValidUntil!.Value;
            quote.SubtotalAmount = quote.TotalAmount = calculated.Total!.Value;
            quote.DiscountAmount = 0;
            // Force the aggregate version to advance even when only a child changes.
            db.Entry(quote).Property(q => q.TotalAmount).IsModified = true;
            await db.SaveChangesAsync(ct);

            db.QuotationChargeItems.RemoveRange(old.Where(i => plan.RemovedIds.Contains(i.Id)));
            // Stage retained rows at unused positive sequences before swaps, preserving their IDs.
            // UNIQUE(quotation_id, sequence_number) is immediate in the authoritative SQL.
            foreach (var item in old.Where(i => plan.TemporarySequences.ContainsKey(i.Id)))
                item.SequenceNumber = plan.TemporarySequences[item.Id];
            await db.SaveChangesAsync(ct);
            var amounts = calculated.Lines.ToDictionary(i => i.ClientKey, i => i.Amount);
            foreach (var row in items)
            {
                var item = row.Id.HasValue ? byId[row.Id.Value] : new QuotationChargeItem { QuotationId = id };
                if (!row.Id.HasValue) db.QuotationChargeItems.Add(item);
                ApplyLine(item, row, amounts[row.ClientKey]);
            }
            await db.SaveChangesAsync(ct);
            var result = await read.GetByIdAsync(id, ct);
            StaffScope.Audit(db, actor, clock.GetUtcNow(), "QUOTATION", id, "QUOTATION_DRAFT_UPDATED",
                new { quote.VersionNumber, beforeVersion, afterVersion = result.Quotation.RowVersion, status = result.Quotation.Status, beforeReview, afterReview = InternalReviewRules.Code(quote.InternalReviewStatus), correctedAfterReturn });
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        { throw new ConflictException("Báo giá đã được cập nhật bởi phiên khác. Hãy tải lại."); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23514", ConstraintName: "ck_quote_charge_amount" })
        { throw new ConflictException("Chưa thể lưu do quy tắc tiền của máy chủ chưa đồng bộ. Cần quản trị viên kiểm tra cập nhật dữ liệu trước khi thử lại."); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "55P03" or "40P01" or "40001" })
        { throw new ConflictException("Có thao tác đồng thời trên báo giá. Hãy tải lại trước khi thử tiếp."); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23503" })
        { throw new ConflictException("Dữ liệu tham chiếu đã thay đổi. Hãy tải lại báo giá trước khi thử tiếp."); }
        catch (Npgsql.PostgresException e) when (e.SqlState is "55P03" or "40P01" or "40001")
        { throw new ConflictException("Có thao tác đồng thời trên báo giá. Hãy tải lại trước khi thử tiếp."); }
    }
    private async Task<QuotationPricingService.Prepared?> PreparePricingAsync(
        QuotationDraftInput input, TransportRequest request, CancellationToken ct)
    {
        if (input.UseRoutePricing)
        {
            if (input.PricingRuleId.HasValue) throw Field("PricingRuleId", "Bảng giá theo tuyến được máy chủ chọn.");
            return await (pricing ?? throw new InvalidOperationException("Route pricing is unavailable."))
                .PrepareAsync(input, request, ct);
        }
        if (input.Items.Any(i => i.ChargeType == "TRIP_FARE"))
            throw Field("Items", "Cước chuyến do hệ thống tính từ bảng giá.");
        return null;
    }

    private static QuotationCalculation CalculateGenerated(QuotationDraftInput input, List<QuotationChargeInput> items)
    {
        var result = QuotationAmountCalculator.Calculate(new CreateQuotationDraftRequest
        {
            RequestId = input.RequestId, DiscountAmount = input.DiscountAmount, Items = items.Select(i=>new QuotationChargeInput { ClientKey=i.ClientKey,SequenceNumber=i.SequenceNumber,ChargeType=i.ChargeType,Description=i.Description,Quantity=i.Quantity,UnitPrice=i.UnitPrice }).ToList()
        });
        if (result.Errors.Count > 0) throw new ValidationException(result.Errors);
        return result;
    }

    private async Task CheckCustomer(long id, CancellationToken ct)
    {
        var customer=await db.Customers.FromSqlInterpolated($"SELECT * FROM public.customers WHERE customer_id={id} FOR SHARE").AsNoTracking().SingleOrDefaultAsync(ct);
        var errors=QuotationDraftRules.ValidateCustomer(customer);
        if(errors.Count>0)throw new ValidationException(errors);
    }
    private async Task CheckSigningHistory(long requestId,CancellationToken ct)
    {
        if(await db.Contracts.AnyAsync(c=>c.RequestId==requestId&&(c.Status==ContractStatus.Active||c.AcceptedAt!=null),ct))
            throw new ConflictException("Yêu cầu có hợp đồng ACTIVE hoặc lịch sử đã ký cần đối soát; không lập/sửa giá thay thế trong phạm vi này.");
    }
    private static ValidationException Field(string key, string message)
        => new(new Dictionary<string, string[]> { [key] = [message] });
    private static void ApplyLine(QuotationChargeItem item, QuotationChargeInput row, decimal amount)
    {
        item.Description = row.Description;
        item.ChargeType = row.ChargeType switch
        {
            "OUTSIDE_AREA" => QuotationChargeType.OutsideArea, "EXTRA_STOP" => QuotationChargeType.ExtraStop,
            "SPECIAL_HANDLING" => QuotationChargeType.SpecialHandling,
            "TRIP_FARE" => QuotationChargeType.TripFare,
            _ => Enum.Parse<QuotationChargeType>(row.ChargeType, true)
        };
        item.Quantity = row.Quantity!.Value; item.UnitPrice = row.UnitPrice!.Value;
        item.Amount = amount; item.SequenceNumber = row.SequenceNumber;
    }
}
