using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.RegularCustomers;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Staff;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.TransportRequests;

public sealed partial class TransportRequestWriteService
{
    public async Task<TransportRequestDetailResponse> CreateFromTemplateAsync(
        CreateTransportRequestFromTemplateRequest request,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null)
    {
        if (request.CustomerId is null || request.TemplateId is null)
        {
            throw new BadRequestException("Vui lòng chọn khách hàng và mẫu vận chuyển.");
        }

        if (request.RequestedPickupAt.HasValue
            && request.RequestedDeliveryAt.HasValue
            && request.RequestedDeliveryAt.Value <= request.RequestedPickupAt.Value)
        {
            throw new BadRequestException("Thời gian giao dự kiến phải sau thời gian lấy dự kiến.");
        }

        var customerId = request.CustomerId.Value;
        var templateId = request.TemplateId.Value;
        var effectiveKey = ResolveIdempotencyKey(request.CommandId, idempotencyKey);
        const string requestPath = "/api/transport-requests/from-template";
        var requestHash = effectiveKey is null
            ? null
            : ComputeRequestHash(new
            {
                customerId,
                templateId,
                requestedPickupAt = request.RequestedPickupAt?.ToUniversalTime(),
                requestedDeliveryAt = request.RequestedDeliveryAt?.ToUniversalTime(),
                request.UseFrameworkAgreement,
                note = NormalizeOptional(request.Note)
            });

        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        try
        {
            if (effectiveKey is not null)
            {
                var replayed = await TryReplayIdempotencyAsync(requestPath, effectiveKey, requestHash!, cancellationToken);
                if (replayed is not null)
                {
                    if (transaction is not null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }
                    return replayed;
                }
            }

            var template = await dbContext.CustomerOrderTemplates
                .AsNoTracking()
                .Include(t => t.Stops)
                .Include(t => t.Lots)
                .SingleOrDefaultAsync(
                    t => t.Id == templateId && t.CustomerId == customerId && t.IsActive,
                    cancellationToken)
                ?? throw new NotFoundException("Không tìm thấy mẫu vận chuyển đang hoạt động của khách hàng.");

            if (template.Stops.Count < 2 || template.Lots.Count < 1)
            {
                throw new BadRequestException("Mẫu vận chuyển chưa đầy đủ điểm dừng hoặc lô hàng.");
            }

            var useFramework = request.UseFrameworkAgreement ?? template.UseFrameworkAgreementByDefault;
            long? frameworkAgreementId = null;

            if (useFramework)
            {
                var (agreement, customer) = await LockActiveAgreementAndCustomerAsync(customerId, cancellationToken);
                if (customer is null)
                {
                    throw new NotFoundException("Không tìm thấy khách hàng.");
                }
                if (agreement is null)
                {
                    throw new ConflictException("Khách hàng chưa có hợp đồng nguyên tắc còn hiệu lực.");
                }
                if (template.Stops.Any(s => s.HandlingProvider is not ("CUSTOMER" or "COMPANY")))
                {
                    throw new BadRequestException("Mọi điểm dừng trong mẫu phải có bên bốc/dỡ trước khi tạo đơn hợp đồng nguyên tắc.");
                }
                frameworkAgreementId = agreement.Id;
            }
            else
            {
                var customer = await LockCustomerForShareAsync(customerId, cancellationToken);
                if (customer is null)
                {
                    throw new NotFoundException("Không tìm thấy khách hàng.");
                }
            }

            await customerService.EnsureEligibleForRequestAsync(customerId, cancellationToken);

            var now = timeProvider.GetUtcNow();
            var geographicStatus = DetermineGeographicStatusFromCoordinates(
                template.Stops.Select(s => (s.Latitude, s.Longitude)).ToArray());

            var entity = new TransportRequest
            {
                RequestCode = TemporaryCode(),
                CustomerId = customerId,
                CreatedByAccountId = actor?.AccountId,
                ParentRequestId = null,
                RequestType = TransportRequestType.Normal,
                SourceType = TransportRequestSourceType.FixedForm,
                SourceTemplateId = template.Id,
                FrameworkAgreementId = frameworkAgreementId,
                Status = TransportRequestStatus.Draft,
                TotalWeightKg = template.Lots.Sum(l => l.WeightKg),
                GeographicStatus = geographicStatus,
                GeographicOverrideReason = null,
                RequestedPickupAt = request.RequestedPickupAt?.ToUniversalTime(),
                RequestedDeliveryAt = request.RequestedDeliveryAt?.ToUniversalTime(),
                CreatedAt = now,
                UpdatedAt = now
            };

            var stopsByTemplateStopId = new Dictionary<long, RequestStop>();
            foreach (var tplStop in template.Stops.OrderBy(s => s.SequenceNumber))
            {
                var stop = new RequestStop
                {
                    StopType = tplStop.StopType,
                    SequenceNumber = tplStop.SequenceNumber,
                    HandlingProvider = tplStop.HandlingProvider,
                    ContactName = tplStop.ContactName,
                    ContactPhone = tplStop.ContactPhone,
                    Address = tplStop.Address,
                    Latitude = tplStop.Latitude,
                    Longitude = tplStop.Longitude,
                    LocationConfirmedAt = tplStop.LocationConfirmedAt,
                    Note = NormalizeOptional(tplStop.Note),
                    CreatedAt = now
                };
                entity.Stops.Add(stop);
                stopsByTemplateStopId[tplStop.Id] = stop;
            }

            dbContext.TransportRequests.Add(entity);
            await dbContext.SaveChangesAsync(cancellationToken);

            entity.RequestCode = BuildCode("REQ", entity.Id);
            var createdLots = new List<CargoLot>();
            foreach (var tplLot in template.Lots.OrderBy(l => l.Id))
            {
                var pickup = stopsByTemplateStopId[tplLot.PickupTemplateStopId];
                var delivery = stopsByTemplateStopId[tplLot.DeliveryTemplateStopId];
                var lot = new CargoLot
                {
                    RequestId = entity.Id,
                    PickupStopId = pickup.Id,
                    DeliveryStopId = delivery.Id,
                    CargoCode = TemporaryCode(),
                    CargoName = tplLot.CargoName,
                    Quantity = tplLot.Quantity,
                    Unit = tplLot.Unit,
                    WeightKg = tplLot.WeightKg,
                    HandlingNote = NormalizeOptional(tplLot.Note ?? request.Note),
                    CreatedAt = now
                };
                entity.CargoLots.Add(lot);
                createdLots.Add(lot);
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            foreach (var lot in createdLots)
            {
                lot.CargoCode = BuildCode("LOT", lot.Id);
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            var result = await readService.GetByIdAsync(entity.Id, cancellationToken);
            WriteAudit(result, "REQUEST_CREATED_FROM_TEMPLATE");
            if (effectiveKey is not null)
            {
                RecordIdempotency(requestPath, effectiveKey, requestHash!, entity.Id, now);
            }
            await dbContext.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result;
        }
        catch (DbUpdateException ex) when (IsIdempotencyUniqueViolation(ex))
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            dbContext.ChangeTracker.Clear();
            return await ReplayAfterUniqueConflictAsync(requestPath, effectiveKey!, requestHash!, ex, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg
            && (pg.SqlState is "23503" or "23514" or "23502" or "P0001" || pg.SqlState.StartsWith("P1", StringComparison.Ordinal)))
        {
            throw new BadRequestException(pg.MessageText);
        }
        catch (Exception ex) when ((ex as PostgresException ?? ex.InnerException as PostgresException)?.SqlState is "40P01" or "55P03")
        {
            throw new ConflictException("Dữ liệu đang được thao tác đồng thời. Vui lòng thử lại.");
        }
    }

    public async Task<TransportRequestDetailResponse> CloneAsync(
        long sourceRequestId,
        CloneTransportRequestRequest request,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null)
    {
        if (request.RequestedPickupAt.HasValue
            && request.RequestedDeliveryAt.HasValue
            && request.RequestedDeliveryAt.Value <= request.RequestedPickupAt.Value)
        {
            throw new BadRequestException("Thời gian giao dự kiến phải sau thời gian lấy dự kiến.");
        }

        var effectiveKey = ResolveIdempotencyKey(request.CommandId, idempotencyKey);
        var requestPath = $"/api/transport-requests/{sourceRequestId}/clone";
        var requestHash = effectiveKey is null
            ? null
            : ComputeRequestHash(new
            {
                sourceRequestId,
                requestedPickupAt = request.RequestedPickupAt?.ToUniversalTime(),
                requestedDeliveryAt = request.RequestedDeliveryAt?.ToUniversalTime(),
                request.UseFrameworkAgreement,
                note = NormalizeOptional(request.Note)
            });

        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        try
        {
            if (effectiveKey is not null)
            {
                var replayed = await TryReplayIdempotencyAsync(requestPath, effectiveKey, requestHash!, cancellationToken);
                if (replayed is not null)
                {
                    if (transaction is not null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }
                    return replayed;
                }
            }

            var source = await dbContext.TransportRequests
                .Active()
                .ForStaff(actor)
                .AsNoTracking()
                .Include(r => r.Stops)
                .Include(r => r.CargoLots)
                .SingleOrDefaultAsync(r => r.Id == sourceRequestId, cancellationToken)
                ?? throw new NotFoundException("Không tìm thấy yêu cầu nguồn trong phạm vi.");

            if (source.RequestType != TransportRequestType.Normal)
            {
                throw new BadRequestException("Chỉ có thể nhân bản yêu cầu thường (NORMAL).");
            }

            var useFramework = request.UseFrameworkAgreement ?? source.FrameworkAgreementId.HasValue;
            long? frameworkAgreementId = null;

            if (useFramework)
            {
                if (source.Stops.Any(s => !s.LocationConfirmedAt.HasValue))
                {
                    throw new BadRequestException("Đơn nguồn có điểm dừng chưa xác nhận bản đồ. Hãy nhân bản không gắn hợp đồng nguyên tắc rồi xác nhận lại bản đồ.");
                }

                if (source.Stops.Any(s => s.HandlingProvider is not ("CUSTOMER" or "COMPANY")))
                {
                    throw new BadRequestException("Đơn nguồn có điểm dừng chưa chọn bên bốc/dỡ. Hãy nhân bản không gắn hợp đồng nguyên tắc rồi bổ sung trước khi gửi duyệt.");
                }

                var (agreement, customer) = await LockActiveAgreementAndCustomerAsync(source.CustomerId, cancellationToken);
                if (customer is null)
                {
                    throw new NotFoundException("Không tìm thấy khách hàng.");
                }
                if (agreement is null)
                {
                    throw new ConflictException("Khách hàng chưa có hợp đồng nguyên tắc còn hiệu lực.");
                }
                frameworkAgreementId = agreement.Id;
            }
            else
            {
                var customer = await LockCustomerForShareAsync(source.CustomerId, cancellationToken);
                if (customer is null)
                {
                    throw new NotFoundException("Không tìm thấy khách hàng.");
                }
            }

            await customerService.EnsureEligibleForRequestAsync(source.CustomerId, cancellationToken);

            var now = timeProvider.GetUtcNow();
            var geographicStatus = source.Stops.Count == 0
                ? GeographicStatus.InArea
                : DetermineGeographicStatusFromCoordinates(
                    source.Stops.Select(s => (s.Latitude, s.Longitude)).ToArray());

            var entity = new TransportRequest
            {
                RequestCode = TemporaryCode(),
                CustomerId = source.CustomerId,
                CreatedByAccountId = actor?.AccountId,
                ParentRequestId = null,
                RequestType = TransportRequestType.Normal,
                SourceType = TransportRequestSourceType.Manual,
                SourceTemplateId = source.SourceTemplateId,
                FrameworkAgreementId = frameworkAgreementId,
                Status = TransportRequestStatus.Draft,
                TotalWeightKg = source.CargoLots.Sum(l => l.WeightKg),
                GeographicStatus = geographicStatus,
                GeographicOverrideReason = null,
                RequestedPickupAt = request.RequestedPickupAt?.ToUniversalTime(),
                RequestedDeliveryAt = request.RequestedDeliveryAt?.ToUniversalTime(),
                CreatedAt = now,
                UpdatedAt = now
            };

            var stopsBySourceStopId = new Dictionary<long, RequestStop>();
            foreach (var srcStop in source.Stops.OrderBy(s => s.SequenceNumber))
            {
                var stop = new RequestStop
                {
                    StopType = srcStop.StopType,
                    SequenceNumber = srcStop.SequenceNumber,
                    HandlingProvider = srcStop.HandlingProvider,
                    ContactName = srcStop.ContactName,
                    ContactPhone = srcStop.ContactPhone,
                    Address = srcStop.Address,
                    Latitude = srcStop.Latitude,
                    Longitude = srcStop.Longitude,
                    // Preserve map confirmation provenance strictly from verified historical rows.
                    LocationConfirmedAt = srcStop.LocationConfirmedAt,
                    Note = NormalizeOptional(srcStop.Note),
                    CreatedAt = now
                };
                entity.Stops.Add(stop);
                stopsBySourceStopId[srcStop.Id] = stop;
            }

            dbContext.TransportRequests.Add(entity);
            await dbContext.SaveChangesAsync(cancellationToken);

            entity.RequestCode = BuildCode("REQ", entity.Id);
            var createdLots = new List<CargoLot>();
            foreach (var srcLot in source.CargoLots.OrderBy(l => l.Id))
            {
                if (!stopsBySourceStopId.TryGetValue(srcLot.PickupStopId, out var pickup)
                    || !stopsBySourceStopId.TryGetValue(srcLot.DeliveryStopId, out var delivery))
                {
                    continue;
                }

                var lot = new CargoLot
                {
                    RequestId = entity.Id,
                    PickupStopId = pickup.Id,
                    DeliveryStopId = delivery.Id,
                    CargoCode = TemporaryCode(),
                    CargoName = srcLot.CargoName,
                    Quantity = srcLot.Quantity,
                    Unit = srcLot.Unit,
                    WeightKg = srcLot.WeightKg,
                    DeclaredValue = srcLot.DeclaredValue,
                    HandlingNote = NormalizeOptional(srcLot.HandlingNote ?? request.Note),
                    CreatedAt = now
                };
                entity.CargoLots.Add(lot);
                createdLots.Add(lot);
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            foreach (var lot in createdLots)
            {
                lot.CargoCode = BuildCode("LOT", lot.Id);
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            var result = await readService.GetByIdAsync(entity.Id, cancellationToken);
            WriteAudit(result, "REQUEST_CLONED");
            if (effectiveKey is not null)
            {
                RecordIdempotency(requestPath, effectiveKey, requestHash!, entity.Id, now);
            }
            await dbContext.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result;
        }
        catch (DbUpdateException ex) when (IsIdempotencyUniqueViolation(ex))
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            dbContext.ChangeTracker.Clear();
            return await ReplayAfterUniqueConflictAsync(requestPath, effectiveKey!, requestHash!, ex, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg
            && (pg.SqlState is "23503" or "23514" or "23502" or "P0001" || pg.SqlState.StartsWith("P1", StringComparison.Ordinal)))
        {
            throw new BadRequestException(pg.MessageText);
        }
        catch (Exception ex) when ((ex as PostgresException ?? ex.InnerException as PostgresException)?.SqlState is "40P01" or "55P03")
        {
            throw new ConflictException("Dữ liệu đang được thao tác đồng thời. Vui lòng thử lại.");
        }
    }

    private async Task<(CustomerFrameworkAgreement? Agreement, Customer? Customer)> LockActiveAgreementAndCustomerAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        List<CustomerFrameworkAgreement> agreements;
        if (dbContext.Database.IsNpgsql())
        {
            // Canonical DAG: customer_framework_agreements (ordered by agreement_id ASC FOR SHARE) -> customers (FOR SHARE).
            agreements = await dbContext.CustomerFrameworkAgreements
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM public.customer_framework_agreements
                    WHERE customer_id = {customerId}
                    ORDER BY agreement_id ASC
                    FOR SHARE
                    """)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
        }
        else
        {
            agreements = await dbContext.CustomerFrameworkAgreements
                .AsNoTracking()
                .Where(a => a.CustomerId == customerId)
                .OrderBy(a => a.Id)
                .ToListAsync(cancellationToken);
        }

        var customer = await LockCustomerForShareAsync(customerId, cancellationToken);
        var decisionNow = timeProvider.GetUtcNow();
        if (customer is null)
        {
            return (null, null);
        }

        if (!customer.IsRegular)
        {
            throw new ConflictException("Chỉ khách quen mới được gắn hợp đồng nguyên tắc.");
        }

        var active = agreements.FirstOrDefault(a =>
            FrameworkAgreementRules.IsCurrentlyValid(a.Status, a.EffectiveFrom, a.EffectiveTo, decisionNow));
        return (active, customer);
    }

    private async Task<Customer?> LockCustomerForShareAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        if (dbContext.Database.IsNpgsql())
        {
            return (await dbContext.Customers
                .FromSqlInterpolated($"""
                    SELECT *
                    FROM public.customers
                    WHERE customer_id = {customerId}
                    FOR SHARE
                    """)
                .AsNoTracking()
                .ToListAsync(cancellationToken))
                .SingleOrDefault();
        }

        return await dbContext.Customers
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == customerId, cancellationToken);
    }

    private GeographicStatus DetermineGeographicStatusFromCoordinates(
        IReadOnlyList<(decimal Latitude, decimal Longitude)> coordinates)
    {
        var hasOutsidePoint = false;
        foreach (var (lat, lon) in coordinates)
        {
            var check = serviceAreaValidator.Validate(new GeoCoordinate((double)lat, (double)lon));
            if (!check.IsInServiceArea.HasValue)
            {
                throw new GeoProviderException(GeoFailure.ServiceAreaUnavailable);
            }

            if (!check.IsInServiceArea.Value)
            {
                hasOutsidePoint = true;
            }
        }

        return hasOutsidePoint
            ? GeographicStatus.OutsideWarning
            : GeographicStatus.InArea;
    }

    private static string? ResolveIdempotencyKey(Guid? commandId, string? headerKey)
    {
        var trimmedHeader = string.IsNullOrWhiteSpace(headerKey) ? null : headerKey.Trim();
        if (commandId.HasValue && commandId.Value == Guid.Empty)
        {
            throw new BadRequestException("CommandId không hợp lệ.");
        }

        if (commandId.HasValue && trimmedHeader is not null)
        {
            var compact = commandId.Value.ToString("N");
            var dashed = commandId.Value.ToString("D");
            if (!string.Equals(compact, trimmedHeader, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(dashed, trimmedHeader, StringComparison.OrdinalIgnoreCase))
            {
                throw new BadRequestException("CommandId và Idempotency-Key không khớp nhau.");
            }
        }

        var key = commandId?.ToString("N")
            ?? (trimmedHeader is not null && Guid.TryParse(trimmedHeader, out var parsedHeader)
                ? parsedHeader.ToString("N")
                : trimmedHeader);
        if (key is not null && (key.Length < 8 || key.Length > 150))
        {
            throw new BadRequestException("Idempotency-Key phải dài từ 8 đến 150 ký tự.");
        }

        return key;
    }

    private static string ComputeRequestHash(object payload)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));

    private async Task<TransportRequestDetailResponse?> TryReplayIdempotencyAsync(
        string requestPath,
        string key,
        string requestHash,
        CancellationToken cancellationToken)
    {
        var accountId = actor?.AccountId;
        var existing = await dbContext.IdempotencyRequests
            .AsNoTracking()
            .SingleOrDefaultAsync(
                i => i.AccountId == accountId
                    && i.HttpMethod == IdempotencyHttpMethod.Post
                    && i.RequestPath == requestPath
                    && i.IdempotencyKey == key,
                cancellationToken);
        if (existing is null)
        {
            return null;
        }

        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal)
            || existing.ProcessingStatus != IdempotencyProcessingStatus.Completed
            || existing.ResponseBody is null
            || !existing.ResponseBody.RootElement.TryGetProperty("requestId", out var requestIdElement))
        {
            throw new ConflictException("Mã thao tác đã được sử dụng với nội dung khác hoặc chưa rõ kết quả.");
        }

        return await readService.GetByIdAsync(requestIdElement.GetInt64(), cancellationToken);
    }

    private async Task<TransportRequestDetailResponse> ReplayAfterUniqueConflictAsync(
        string requestPath,
        string key,
        string requestHash,
        Exception originalException,
        CancellationToken cancellationToken)
    {
        var replayed = await TryReplayIdempotencyAsync(requestPath, key, requestHash, cancellationToken);
        return replayed ?? throw new ConflictException("Mã thao tác đã được sử dụng đồng thời.", originalException);
    }

    private void RecordIdempotency(
        string requestPath,
        string key,
        string requestHash,
        long requestId,
        DateTimeOffset now)
    {
        dbContext.IdempotencyRequests.Add(new IdempotencyRequest
        {
            AccountId = actor?.AccountId,
            HttpMethod = IdempotencyHttpMethod.Post,
            RequestPath = requestPath,
            IdempotencyKey = key,
            RequestHash = requestHash,
            ProcessingStatus = IdempotencyProcessingStatus.Completed,
            ResponseStatusCode = 201,
            ResponseBody = JsonSerializer.SerializeToDocument(new { requestId }),
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = now,
            ExpiresAt = now.AddDays(30)
        });
    }

    private static bool IsIdempotencyUniqueViolation(DbUpdateException ex)
        => ex.InnerException is PostgresException pg
            && pg.SqlState == PostgresErrorCodes.UniqueViolation
            && pg.ConstraintName is "ux_idempotency_account" or "ux_idempotency_system";
}
