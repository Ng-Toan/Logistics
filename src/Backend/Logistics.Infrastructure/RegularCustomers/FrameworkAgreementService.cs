using System.Data;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.RegularCustomers;
using Logistics.Contracts.RegularCustomers;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.RegularCustomers;

public sealed class FrameworkAgreementService(
    LogisticsDbContext db,
    TimeProvider clock) : IFrameworkAgreementService
{
    public async Task<IReadOnlyList<FrameworkAgreementResponse>> GetListAsync(
        long? customerId = null,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var query = db.CustomerFrameworkAgreements
            .AsNoTracking()
            .Include(a => a.Customer)
            .Include(a => a.DefaultVehicleType)
            .AsQueryable();

        if (customerId.HasValue)
        {
            query = query.Where(a => a.CustomerId == customerId.Value);
        }

        var items = await query
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .ToListAsync(cancellationToken);

        return items.Select(a => ToResponse(a, now)).ToList();
    }

    public async Task<FrameworkAgreementResponse> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        var agreement = await db.CustomerFrameworkAgreements
            .AsNoTracking()
            .Include(a => a.Customer)
            .Include(a => a.DefaultVehicleType)
            .SingleOrDefaultAsync(a => a.Id == id, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        return ToResponse(agreement, clock.GetUtcNow());
    }

    public async Task<FrameworkAgreementResponse?> GetActiveForCustomerAsync(
        long customerId,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var agreement = await db.CustomerFrameworkAgreements
            .AsNoTracking()
            .Include(a => a.Customer)
            .Include(a => a.DefaultVehicleType)
            .Where(a => a.CustomerId == customerId
                && a.Status == FrameworkAgreementStatus.Active
                && a.EffectiveFrom <= now
                && now < a.EffectiveTo)
            .OrderByDescending(a => a.EffectiveTo)
            .FirstOrDefaultAsync(cancellationToken);

        return agreement is null ? null : ToResponse(agreement, now);
    }

    public async Task<FrameworkAgreementResponse> CreateAsync(
        CreateFrameworkAgreementRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        if (request.CustomerId is null || request.EffectiveFrom is null || request.EffectiveTo is null)
        {
            throw new BadRequestException("Vui lòng nhập đầy đủ khách hàng và khoảng thời gian hiệu lực.");
        }

        if (request.EffectiveTo.Value <= request.EffectiveFrom.Value)
        {
            throw new BadRequestException("Thời điểm kết thúc hiệu lực phải sau thời điểm bắt đầu.");
        }

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var customer = await LockCustomerForShareAsync(request.CustomerId.Value, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy khách hàng.");

        EnsureRegularCustomer(customer, requireVerifiedEmail: false);

        if (request.DefaultVehicleTypeId.HasValue)
        {
            await EnsureActiveVehicleTypeAsync(request.DefaultVehicleTypeId.Value, cancellationToken);
        }

        var now = clock.GetUtcNow();
        var agreement = new CustomerFrameworkAgreement
        {
            AgreementNumber = "TMP-" + Guid.NewGuid().ToString("N"),
            CustomerId = customer.Id,
            Status = FrameworkAgreementStatus.Draft,
            EffectiveFrom = request.EffectiveFrom.Value.ToUniversalTime(),
            EffectiveTo = request.EffectiveTo.Value.ToUniversalTime(),
            DefaultVehicleTypeId = request.DefaultVehicleTypeId,
            TermsSummary = string.IsNullOrWhiteSpace(request.TermsSummary) ? null : request.TermsSummary.Trim(),
            CreatedByAccountId = actorAccountId,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.CustomerFrameworkAgreements.Add(agreement);
        await db.SaveChangesAsync(cancellationToken);

        agreement.AgreementNumber = $"FWA{agreement.Id:D6}";
        AddAudit(actorAccountId, agreement.Id, "FRAMEWORK_AGREEMENT_CREATED", new
        {
            agreement.AgreementNumber,
            agreement.CustomerId,
            agreement.EffectiveFrom,
            agreement.EffectiveTo
        }, now);

        await SaveWithConstraintMappingAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(agreement.Id, cancellationToken);
    }

    public async Task<FrameworkAgreementResponse> UpdateAsync(
        long id,
        UpdateFrameworkAgreementRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        if (request.RowVersion is null || request.EffectiveTo is null)
        {
            throw new BadRequestException("Thiếu thông tin cập nhật hợp đồng nguyên tắc.");
        }

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var agreement = await LockAgreementForUpdateAsync(id, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        EnsureRowVersion(agreement.RowVersion, request.RowVersion.Value);

        if (!FrameworkAgreementRules.CanUpdate(agreement.Status))
        {
            throw new ConflictException("Không thể chỉnh sửa hợp đồng nguyên tắc đã hết hạn hoặc đã chấm dứt.");
        }

        if (request.DefaultVehicleTypeId.HasValue)
        {
            await EnsureActiveVehicleTypeAsync(request.DefaultVehicleTypeId.Value, cancellationToken);
        }

        var nextEffectiveFrom = agreement.EffectiveFrom;
        if (agreement.Status == FrameworkAgreementStatus.Draft)
        {
            if (request.EffectiveFrom.HasValue)
            {
                nextEffectiveFrom = request.EffectiveFrom.Value.ToUniversalTime();
            }
        }
        else if (request.EffectiveFrom.HasValue && request.EffectiveFrom.Value.ToUniversalTime() != agreement.EffectiveFrom)
        {
            throw new ConflictException("Không thể thay đổi thời điểm bắt đầu của hợp đồng nguyên tắc đã kích hoạt.");
        }

        var nextEffectiveTo = request.EffectiveTo.Value.ToUniversalTime();
        if (nextEffectiveTo <= nextEffectiveFrom)
        {
            throw new BadRequestException("Thời điểm kết thúc hiệu lực phải sau thời điểm bắt đầu.");
        }

        agreement.EffectiveFrom = nextEffectiveFrom;
        agreement.EffectiveTo = nextEffectiveTo;
        agreement.DefaultVehicleTypeId = request.DefaultVehicleTypeId;
        agreement.TermsSummary = string.IsNullOrWhiteSpace(request.TermsSummary) ? null : request.TermsSummary.Trim();

        var now = clock.GetUtcNow();
        agreement.UpdatedAt = now;

        AddAudit(actorAccountId, agreement.Id, "FRAMEWORK_AGREEMENT_UPDATED", new
        {
            agreement.Status,
            agreement.EffectiveFrom,
            agreement.EffectiveTo,
            agreement.DefaultVehicleTypeId
        }, now);

        await SaveWithConstraintMappingAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(agreement.Id, cancellationToken);
    }

    public async Task<FrameworkAgreementResponse> ActivateAsync(
        long id,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        // Lock-free lookup of customer_id first so we lock customer agreements strictly in agreement_id ASC order.
        var customerId = await db.CustomerFrameworkAgreements
            .AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => (long?)a.CustomerId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        var agreements = await LockCustomerAgreementsOrderedAsync(customerId, cancellationToken);
        var agreement = agreements.SingleOrDefault(a => a.Id == id)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        EnsureRowVersion(agreement.RowVersion, rowVersion);

        if (!FrameworkAgreementRules.CanActivate(agreement.Status))
        {
            throw new ConflictException("Chỉ có thể kích hoạt hợp đồng nguyên tắc ở trạng thái Nháp.");
        }

        var customer = await LockCustomerForShareAsync(customerId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy khách hàng.");

        var decisionNow = clock.GetUtcNow();
        EnsureRegularCustomer(customer, requireVerifiedEmail: true);

        if (FrameworkAgreementRules.IsExpired(agreement.EffectiveTo, decisionNow))
        {
            throw new ConflictException("Không thể kích hoạt hợp đồng nguyên tắc đã quá thời hạn hiệu lực.");
        }

        var otherActives = agreements
            .Where(a => a.Id != id && a.Status == FrameworkAgreementStatus.Active)
            .ToList();

        foreach (var other in otherActives)
        {
            if (FrameworkAgreementRules.IsExpired(other.EffectiveTo, decisionNow))
            {
                other.Status = FrameworkAgreementStatus.Expired;
                other.StatusReason = "Tự động chuyển hết hạn khi kích hoạt hợp đồng nguyên tắc mới.";
                other.UpdatedAt = decisionNow;
                AddAudit(actorAccountId, other.Id, "FRAMEWORK_AGREEMENT_EXPIRED", new
                {
                    replacedByAgreementId = id,
                    other.EffectiveTo
                }, decisionNow, other.StatusReason);
            }
            else
            {
                throw new ConflictException("Khách hàng đang có một hợp đồng nguyên tắc khác còn hiệu lực.");
            }
        }

        if (otherActives.Count > 0)
        {
            // Persist expiry updates before activating the replacement so ux_framework_agreements_active_customer succeeds.
            await SaveWithConstraintMappingAsync(cancellationToken);
        }

        agreement.Status = FrameworkAgreementStatus.Active;
        agreement.ActivatedAt = decisionNow;
        agreement.ActivatedByAccountId = actorAccountId;
        agreement.StatusReason = null;
        agreement.UpdatedAt = decisionNow;

        AddAudit(actorAccountId, agreement.Id, "FRAMEWORK_AGREEMENT_ACTIVATED", new
        {
            agreement.AgreementNumber,
            agreement.EffectiveFrom,
            agreement.EffectiveTo
        }, decisionNow);

        await SaveWithConstraintMappingAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(agreement.Id, cancellationToken);
    }

    public async Task<FrameworkAgreementResponse> SuspendAsync(
        long id,
        FrameworkAgreementReasonRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        var reason = FrameworkAgreementRules.NormalizeReason(request.Reason)
            ?? throw new BadRequestException("Vui lòng nhập lý do tạm ngưng hợp đồng nguyên tắc.");
        if (request.RowVersion is null)
        {
            throw new BadRequestException("Thiếu phiên bản hợp đồng nguyên tắc.");
        }

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var agreement = await LockAgreementForUpdateAsync(id, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        EnsureRowVersion(agreement.RowVersion, request.RowVersion.Value);

        if (!FrameworkAgreementRules.CanSuspend(agreement.Status))
        {
            throw new ConflictException("Chỉ có thể tạm ngưng hợp đồng nguyên tắc đang hoạt động.");
        }

        var decisionNow = clock.GetUtcNow();
        agreement.Status = FrameworkAgreementStatus.Suspended;
        agreement.StatusReason = reason;
        agreement.UpdatedAt = decisionNow;

        AddAudit(actorAccountId, agreement.Id, "FRAMEWORK_AGREEMENT_SUSPENDED", new
        {
            agreement.AgreementNumber
        }, decisionNow, reason);

        await SaveWithConstraintMappingAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(agreement.Id, cancellationToken);
    }

    public async Task<FrameworkAgreementResponse> ResumeAsync(
        long id,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var customerId = await db.CustomerFrameworkAgreements
            .AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => (long?)a.CustomerId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        var agreements = await LockCustomerAgreementsOrderedAsync(customerId, cancellationToken);
        var agreement = agreements.SingleOrDefault(a => a.Id == id)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        EnsureRowVersion(agreement.RowVersion, rowVersion);

        if (!FrameworkAgreementRules.CanResume(agreement.Status))
        {
            throw new ConflictException("Chỉ có thể mở lại hợp đồng nguyên tắc đang tạm ngưng.");
        }

        var customer = await LockCustomerForShareAsync(customerId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy khách hàng.");

        var decisionNow = clock.GetUtcNow();
        EnsureRegularCustomer(customer, requireVerifiedEmail: true);

        if (FrameworkAgreementRules.IsExpired(agreement.EffectiveTo, decisionNow))
        {
            throw new ConflictException("Hợp đồng nguyên tắc đã quá thời hạn hiệu lực. Hãy gia hạn trước khi mở lại.");
        }

        var otherActives = agreements
            .Where(a => a.Id != id && a.Status == FrameworkAgreementStatus.Active)
            .ToList();

        foreach (var other in otherActives)
        {
            if (FrameworkAgreementRules.IsExpired(other.EffectiveTo, decisionNow))
            {
                other.Status = FrameworkAgreementStatus.Expired;
                other.StatusReason = "Tự động chuyển hết hạn khi mở lại hợp đồng nguyên tắc.";
                other.UpdatedAt = decisionNow;
            }
            else
            {
                throw new ConflictException("Khách hàng đang có một hợp đồng nguyên tắc khác còn hiệu lực.");
            }
        }

        if (otherActives.Count > 0)
        {
            await SaveWithConstraintMappingAsync(cancellationToken);
        }

        agreement.Status = FrameworkAgreementStatus.Active;
        agreement.StatusReason = null;
        agreement.UpdatedAt = decisionNow;

        AddAudit(actorAccountId, agreement.Id, "FRAMEWORK_AGREEMENT_RESUMED", new
        {
            agreement.AgreementNumber,
            agreement.EffectiveTo
        }, decisionNow);

        await SaveWithConstraintMappingAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(agreement.Id, cancellationToken);
    }

    public async Task<FrameworkAgreementResponse> TerminateAsync(
        long id,
        FrameworkAgreementReasonRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        var reason = FrameworkAgreementRules.NormalizeReason(request.Reason)
            ?? throw new BadRequestException("Vui lòng nhập lý do chấm dứt hợp đồng nguyên tắc.");
        if (request.RowVersion is null)
        {
            throw new BadRequestException("Thiếu phiên bản hợp đồng nguyên tắc.");
        }

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var agreement = await LockAgreementForUpdateAsync(id, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        EnsureRowVersion(agreement.RowVersion, request.RowVersion.Value);

        if (!FrameworkAgreementRules.CanTerminate(agreement.Status))
        {
            throw new ConflictException("Chỉ có thể chấm dứt hợp đồng nguyên tắc đang hoạt động hoặc tạm ngưng.");
        }

        var decisionNow = clock.GetUtcNow();
        agreement.Status = FrameworkAgreementStatus.Terminated;
        agreement.StatusReason = reason;
        agreement.UpdatedAt = decisionNow;

        AddAudit(actorAccountId, agreement.Id, "FRAMEWORK_AGREEMENT_TERMINATED", new
        {
            agreement.AgreementNumber
        }, decisionNow, reason);

        await SaveWithConstraintMappingAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(agreement.Id, cancellationToken);
    }

    public async Task<FrameworkAgreementResponse> MarkExpiredAsync(
        long id,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var agreement = await LockAgreementForUpdateAsync(id, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng nguyên tắc.");

        EnsureRowVersion(agreement.RowVersion, rowVersion);

        var decisionNow = clock.GetUtcNow();
        if (!FrameworkAgreementRules.CanMarkExpired(agreement.Status, agreement.EffectiveTo, decisionNow))
        {
            throw new ConflictException("Chỉ có thể đánh dấu hết hạn khi hợp đồng đang hoạt động/tạm ngưng và đã quá hạn hiệu lực.");
        }

        agreement.Status = FrameworkAgreementStatus.Expired;
        agreement.StatusReason = "Admin đánh dấu hết hạn sau thời điểm hiệu lực.";
        agreement.UpdatedAt = decisionNow;

        AddAudit(actorAccountId, agreement.Id, "FRAMEWORK_AGREEMENT_EXPIRED", new
        {
            agreement.AgreementNumber,
            agreement.EffectiveTo
        }, decisionNow, agreement.StatusReason);

        await SaveWithConstraintMappingAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(agreement.Id, cancellationToken);
    }

    private async Task<List<CustomerFrameworkAgreement>> LockCustomerAgreementsOrderedAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql())
        {
            return await db.CustomerFrameworkAgreements
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM public.customer_framework_agreements
                    WHERE customer_id = {customerId}
                    ORDER BY agreement_id ASC
                    FOR UPDATE
                    """)
                .ToListAsync(cancellationToken);
        }

        return await db.CustomerFrameworkAgreements
            .Where(a => a.CustomerId == customerId)
            .OrderBy(a => a.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task<CustomerFrameworkAgreement?> LockAgreementForUpdateAsync(
        long agreementId,
        CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql())
        {
            return await db.CustomerFrameworkAgreements
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM public.customer_framework_agreements
                    WHERE agreement_id = {agreementId}
                    FOR UPDATE
                    """)
                .SingleOrDefaultAsync(cancellationToken);
        }

        return await db.CustomerFrameworkAgreements
            .SingleOrDefaultAsync(a => a.Id == agreementId, cancellationToken);
    }

    private async Task<Customer?> LockCustomerForShareAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql())
        {
            return await db.Customers
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM public.customers
                    WHERE customer_id = {customerId}
                    FOR SHARE
                    """)
                .SingleOrDefaultAsync(cancellationToken);
        }

        return await db.Customers
            .SingleOrDefaultAsync(c => c.Id == customerId, cancellationToken);
    }

    private async Task EnsureActiveVehicleTypeAsync(long vehicleTypeId, CancellationToken cancellationToken)
    {
        var exists = await db.VehicleTypes
            .AsNoTracking()
            .AnyAsync(v => v.Id == vehicleTypeId && v.IsActive, cancellationToken);
        if (!exists)
        {
            throw new BadRequestException("Loại xe mặc định không tồn tại hoặc đã ngừng sử dụng.");
        }
    }

    private static void EnsureRegularCustomer(Customer customer, bool requireVerifiedEmail)
    {
        if (!customer.IsActive)
        {
            throw new ConflictException("Khách hàng đã ngừng sử dụng.");
        }

        if (requireVerifiedEmail && !customer.EmailVerifiedAt.HasValue)
        {
            throw new ConflictException("Khách hàng phải xác minh email trước khi kích hoạt hợp đồng nguyên tắc.");
        }

        if (!customer.IsRegular)
        {
            throw new ConflictException("Chỉ khách quen mới được gắn hợp đồng nguyên tắc.");
        }
    }

    private static void EnsureRowVersion(long actual, long expected)
    {
        if (actual != expected)
        {
            throw new ConflictException("Hợp đồng nguyên tắc đã thay đổi. Vui lòng tải lại trước khi thao tác.");
        }
    }

    private async Task SaveWithConstraintMappingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Hợp đồng nguyên tắc đã thay đổi. Vui lòng tải lại trước khi thao tác.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            if (pg.SqlState == PostgresErrorCodes.UniqueViolation
                && pg.ConstraintName == "ux_framework_agreements_active_customer")
            {
                throw new ConflictException("Khách hàng đang có một hợp đồng nguyên tắc khác còn hiệu lực.");
            }

            if (pg.SqlState is "P1401" or "P1402" or "P1403" or "P1404" or "P1405" or "P1406")
            {
                throw new ConflictException(pg.MessageText);
            }

            throw;
        }
    }

    private void AddAudit(
        long actorAccountId,
        long agreementId,
        string action,
        object metadata,
        DateTimeOffset now,
        string? reason = null)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorAccountId = actorAccountId,
            ActorType = AuditActorType.Admin,
            EntityType = "FRAMEWORK_AGREEMENT",
            EntityId = agreementId,
            Action = action,
            Description = action,
            Metadata = System.Text.Json.JsonSerializer.SerializeToDocument(metadata),
            Reason = reason,
            CreatedAt = now
        });
    }

    private static FrameworkAgreementResponse ToResponse(CustomerFrameworkAgreement agreement, DateTimeOffset now)
    {
        var effectiveStatus = FrameworkAgreementRules.ComputeEffectiveStatus(agreement.Status, agreement.EffectiveTo, now);
        var isCurrentlyValid = FrameworkAgreementRules.IsCurrentlyValid(
            agreement.Status,
            agreement.EffectiveFrom,
            agreement.EffectiveTo,
            now);

        return new FrameworkAgreementResponse(
            agreement.Id,
            agreement.AgreementNumber,
            agreement.CustomerId,
            agreement.Customer?.CustomerCode ?? string.Empty,
            agreement.Customer?.CustomerName ?? string.Empty,
            FrameworkAgreementRules.ToApiStatus(agreement.Status),
            FrameworkAgreementRules.ToApiStatus(effectiveStatus),
            isCurrentlyValid,
            agreement.EffectiveFrom,
            agreement.EffectiveTo,
            agreement.DefaultVehicleTypeId,
            agreement.DefaultVehicleType?.Name,
            agreement.TermsSummary,
            agreement.StatusReason,
            agreement.ActivatedAt,
            agreement.ActivatedByAccountId,
            agreement.RowVersion,
            agreement.CreatedAt,
            agreement.UpdatedAt);
    }
}
