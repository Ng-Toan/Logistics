using System.Data;
using Logistics.Application.Common.Exceptions;
using Logistics.Infrastructure.Staff;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.TransportRequests;

public sealed partial class TransportRequestWriteService
{
    public async Task<TransportRequestDetailResponse> SubmitAsync(long id,
        SubmitTransportRequestRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.RowVersion.HasValue || request.RowVersion < 0)
            throw new ValidationException(new Dictionary<string, string[]> { ["RowVersion"] = ["Thiếu hoặc sai phiên bản yêu cầu."] });
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            var rows = await dbContext.TransportRequests.FromSqlInterpolated(
                $"SELECT * FROM public.transport_requests WHERE request_id = {id} AND deleted_at IS NULL FOR UPDATE").ToListAsync(cancellationToken);
            var entity = rows.SingleOrDefault() ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
            actor.RequireRequest(entity);
            var beforeVersion = entity.RowVersion;
            if (entity.Status != TransportRequestStatus.Draft || entity.RowVersion != request.RowVersion)
                throw new ConflictException("Yêu cầu đã thay đổi hoặc không còn ở trạng thái nháp. Hãy tải lại trước khi gửi.");
            if (entity.SourceType is not (TransportRequestSourceType.Manual or TransportRequestSourceType.Excel or TransportRequestSourceType.FixedForm) || entity.RequestType != TransportRequestType.Normal)
                throw new BadRequestException("Chỉ gửi duyệt yêu cầu thường từ Manual, Excel hoặc FixedForm qua chức năng này.");

            if (entity.FrameworkAgreementId is { } faId)
            {
                // Canonical DAG: transport_requests (already locked) -> customer_framework_agreements (FOR SHARE) -> customers (FOR SHARE).
                var agreement = dbContext.Database.IsNpgsql()
                    ? (await dbContext.CustomerFrameworkAgreements.FromSqlInterpolated(
                        $"SELECT * FROM public.customer_framework_agreements WHERE agreement_id = {faId} FOR SHARE")
                        .AsNoTracking().ToListAsync(cancellationToken)).SingleOrDefault()
                    : await dbContext.CustomerFrameworkAgreements.AsNoTracking()
                        .SingleOrDefaultAsync(a => a.Id == faId, cancellationToken);
                var customer = await LockCustomerForShareAsync(entity.CustomerId, cancellationToken);
                var decisionNow = timeProvider.GetUtcNow();
                if (customer is null || !customer.IsActive || !customer.EmailVerifiedAt.HasValue || !customer.IsRegular)
                    throw new ConflictException("Khách hàng phải đang hoạt động, đã xác minh email và là khách quen khi gửi đơn hợp đồng nguyên tắc.");
                if (agreement is null
                    || agreement.CustomerId != entity.CustomerId
                    || !Logistics.Application.RegularCustomers.FrameworkAgreementRules.IsCurrentlyValid(
                        agreement.Status,
                        agreement.EffectiveFrom,
                        agreement.EffectiveTo,
                        decisionNow))
                    throw new ConflictException("Hợp đồng nguyên tắc không còn hiệu lực tại thời điểm gửi duyệt.");
            }
            else
            {
                await LockCustomerForShareAsync(entity.CustomerId, cancellationToken);
            }

            await customerService.EnsureEligibleForRequestAsync(entity.CustomerId, cancellationToken);
            await dbContext.Entry(entity).Collection(r => r.Stops).LoadAsync(cancellationToken);
            await dbContext.Entry(entity).Collection(r => r.CargoLots).LoadAsync(cancellationToken);
            var isCloned = await dbContext.AuditLogs.AsNoTracking()
                .AnyAsync(a => a.EntityType == "TRANSPORT_REQUEST" && a.EntityId == entity.Id && a.Action == "REQUEST_CLONED", cancellationToken);
            if ((entity.FrameworkAgreementId.HasValue || isCloned)
                && entity.Stops.Any(s => s.HandlingProvider is not ("CUSTOMER" or "COMPANY")))
                throw new BadRequestException("Mọi điểm dừng phải chọn bên bốc/dỡ trước khi gửi duyệt.");
            var errors = TransportRequestSubmissionValidator.Validate(entity);
            if (errors.Count > 0) throw new ValidationException(errors);
            var keys = entity.Stops.ToDictionary(s => s.Id, _ => Guid.NewGuid());
            var input = new UpdateTransportRequestDraftRequest
            {
                CustomerId = entity.CustomerId, RowVersion = entity.RowVersion,
                RequestedPickupAt = entity.RequestedPickupAt,
                RequestedDeliveryAt = entity.RequestedDeliveryAt,
                Stops = entity.Stops.Select(s => new RequestStopInput
                {
                    Id = s.Id, ClientKey = keys[s.Id], StopType = s.StopType == StopType.Pickup ? "PICKUP" : "DELIVERY",
                    HandlingProvider = s.HandlingProvider, SequenceNumber = s.SequenceNumber, ContactName = s.ContactName, ContactPhone = s.ContactPhone,
                    Address = s.Address, Latitude = s.Latitude, Longitude = s.Longitude,
                    WindowStartAt = s.WindowStartAt, WindowEndAt = s.WindowEndAt, Note = s.Note
                }).ToList(),
                CargoLots = entity.CargoLots.Select(l => new CargoLotInput
                {
                    Id = l.Id, CargoName = l.CargoName, Unit = l.Unit, Quantity = l.Quantity,
                    WeightKg = l.WeightKg, VolumeM3 = l.VolumeM3, DeclaredValue = l.DeclaredValue,
                    PickupStopKey = keys[l.PickupStopId], DeliveryStopKey = keys[l.DeliveryStopId], HandlingNote = l.HandlingNote
                }).ToList()
            };
            errors = TransportRequestDraftValidator.Validate(input, timeProvider, requireHandling: false);
            if (errors.Count > 0) throw new ValidationException(errors);
            var totalWeight = CalculateTotalWeight(input.CargoLots);
            entity.TotalWeightKg = totalWeight;
            entity.GeographicStatus = DetermineGeographicStatus(input.Stops);
            entity.GeographicOverrideReason = null;
            entity.Status = TransportRequestStatus.PendingReview;
            await dbContext.SaveChangesAsync(cancellationToken);
            var result = await readService.GetByIdAsync(id, cancellationToken);
            WriteAudit(result, "REQUEST_SUBMITTED", beforeVersion, "Draft");
            var writer = notifications ?? new Logistics.Infrastructure.Notifications.NotificationWriter(dbContext, timeProvider);
            await writer.AddForActiveAdminsAsync(
                NotificationType.System,
                $"Yêu cầu mới chờ duyệt: {entity.RequestCode}",
                $"Yêu cầu vận chuyển {entity.RequestCode} vừa được gửi và đang chờ quản trị viên duyệt.",
                "TRANSPORT_REQUEST",
                entity.Id,
                cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (DbUpdateConcurrencyException) { throw new ConflictException("Yêu cầu đã thay đổi trong lúc gửi duyệt."); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException p && p.SqlState is "40P01" or "55P03")
        { throw new ConflictException("Yêu cầu đang được thao tác đồng thời. Hãy tải lại."); }
        catch (PostgresException p) when (p.SqlState is "40P01" or "55P03")
        { throw new ConflictException("Yêu cầu đang được thao tác đồng thời. Hãy tải lại."); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException p
            && (p.SqlState is "23503" or "23514" or "23502" or "P0001" || p.SqlState.StartsWith("P1", StringComparison.Ordinal)))
        { throw new BadRequestException("Dữ liệu không thỏa điều kiện gửi duyệt. Thao tác gửi đã được hủy."); }
    }
}
