using System.Data;
using Logistics.Application.Common.Exceptions;
using Logistics.Infrastructure.Staff;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.TransportRequests;

public sealed partial class TransportRequestWriteService
{
    public async Task<TransportRequestDetailResponse> UpdateDraftAsync(
        long id,
        UpdateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        var errors = TransportRequestDraftValidator.Validate(request, timeProvider, requireHandling: false);

        if (errors.Count > 0)
        {
            throw new ValidationException(errors);
        }

        var totalWeight = CalculateTotalWeight(request.CargoLots);

        await using var transaction =
            await dbContext.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken);

        try
        {
            // Khóa Request trước khi kiểm phiên bản và sửa aggregate.
            var requests = await dbContext.TransportRequests
                .FromSqlInterpolated(
                    $"""
                    SELECT *
                    FROM public.transport_requests
                    WHERE request_id = {id} AND deleted_at IS NULL
                    FOR UPDATE
                    """)
                .ToListAsync(cancellationToken);

            var entity = requests.SingleOrDefault()
                ?? throw new NotFoundException(
                    "Không tìm thấy yêu cầu vận chuyển.");

            actor.RequireRequest(entity);
            var beforeVersion = entity.RowVersion;
            if (entity.Status != TransportRequestStatus.Draft)
            {
                throw new ConflictException(
                    "Chỉ được sửa yêu cầu đang ở trạng thái nháp.");
            }

            if (entity.SourceType is not (TransportRequestSourceType.Manual or TransportRequestSourceType.Excel or TransportRequestSourceType.FixedForm)
                || entity.RequestType != TransportRequestType.Normal)
            {
                throw new BadRequestException(
                    "Chức năng này chỉ sửa yêu cầu thường từ Manual, Excel hoặc FixedForm.");
            }

            if (entity.RowVersion != request.RowVersion!.Value)
            {
                throw new ConflictException(
                    "Yêu cầu đã được cập nhật bởi thao tác khác. " +
                    "Vui lòng tải lại trước khi sửa.");
            }

            if (await dbContext.Trips.AnyAsync(
                    trip => trip.RequestId == id,
                    cancellationToken))
            {
                throw new ConflictException(
                    "Yêu cầu đã có chuyến, không được sửa điểm hoặc lô hàng.");
            }

            var oldStops = await dbContext.RequestStops
                .Where(stop => stop.RequestId == id)
                .ToListAsync(cancellationToken);

            var oldLots = await dbContext.CargoLots
                .Where(lot => lot.RequestId == id)
                .ToListAsync(cancellationToken);

            var beforePricing = PricingFingerprint(oldStops, oldLots);
            var stopsById = oldStops.ToDictionary(stop => stop.Id);
            var lotsById = oldLots.ToDictionary(lot => lot.Id);

            // ID client gửi phải thuộc đúng Request.
            foreach (var input in request.Stops)
            {
                if (input.Id.HasValue
                    && !stopsById.ContainsKey(input.Id.Value))
                {
                    throw new BadRequestException(
                        "Có ID điểm không thuộc yêu cầu đang sửa.");
                }
            }

            foreach (var input in request.CargoLots)
            {
                if (input.Id.HasValue
                    && !lotsById.ContainsKey(input.Id.Value))
                {
                    throw new BadRequestException(
                        "Có ID lô hàng không thuộc yêu cầu đang sửa.");
                }
            }

            // Giữ tương thích null cho điểm lịch sử chưa có Bốc/dỡ,
            // nhưng không cho xóa lựa chọn đã được xác định trước đó.
            var handlingErrors = new Dictionary<string, string[]>();
            for (var index = 0; index < request.Stops.Count; index++)
            {
                var input = request.Stops[index];
                if (input.Id.HasValue
                    && stopsById.TryGetValue(input.Id.Value, out var existingStop)
                    && !string.IsNullOrEmpty(existingStop.HandlingProvider)
                    && Logistics.Contracts.Quotations.HandlingProviderValidation.Error(input.HandlingProvider, required: true) is { } handlingError)
                {
                    handlingErrors[$"Stops[{index}].HandlingProvider"] = [handlingError];
                }
            }

            if (handlingErrors.Count > 0)
            {
                throw new ValidationException(handlingErrors);
            }

            var customerId = request.CustomerId!.Value;

            // Giữ đúng guard SQL: Request đã có lô hoặc Request con
            // không được đổi Customer.
            if (customerId != entity.CustomerId
                && (oldLots.Count > 0
                    || await dbContext.TransportRequests.AnyAsync(
                        item => item.ParentRequestId == id,
                        cancellationToken)))
            {
                throw new BadRequestException(
                    "Yêu cầu đã có lô hàng hoặc yêu cầu con, " +
                    "không được đổi Customer.");
            }

            if (customerId != entity.CustomerId
                && entity.FrameworkAgreementId.HasValue
                && request.UseFrameworkAgreement is null)
            {
                throw new BadRequestException(
                    "Không thể đổi khách hàng khi đơn đang gắn hợp đồng nguyên tắc. Hãy bỏ chọn hợp đồng nguyên tắc trước.");
            }

            long? nextFrameworkAgreementId = entity.FrameworkAgreementId;
            if (request.UseFrameworkAgreement == false)
            {
                nextFrameworkAgreementId = null;
                var lockedCustomer = await LockCustomerForShareAsync(customerId, cancellationToken);
                if (lockedCustomer is null)
                {
                    throw new NotFoundException("Không tìm thấy khách hàng.");
                }
            }
            else if (request.UseFrameworkAgreement == true
                || (request.UseFrameworkAgreement is null && entity.FrameworkAgreementId.HasValue))
            {
                var (activeAgreement, lockedCustomer) = await LockActiveAgreementAndCustomerAsync(customerId, cancellationToken);
                if (lockedCustomer is null)
                {
                    throw new NotFoundException("Không tìm thấy khách hàng.");
                }

                if (request.UseFrameworkAgreement == true)
                {
                    if (activeAgreement is null)
                    {
                        throw new ConflictException("Khách hàng chưa có hợp đồng nguyên tắc còn hiệu lực.");
                    }

                    if (request.Stops.Any(s => s.HandlingProvider is not ("CUSTOMER" or "COMPANY")))
                    {
                        throw new BadRequestException("Đơn theo hợp đồng nguyên tắc phải chọn bên bốc/dỡ cho toàn bộ điểm dừng.");
                    }

                    nextFrameworkAgreementId = activeAgreement.Id;
                }
            }
            else
            {
                var lockedCustomer = await LockCustomerForShareAsync(customerId, cancellationToken);
                if (lockedCustomer is null)
                {
                    throw new NotFoundException("Không tìm thấy khách hàng.");
                }
            }

            await customerService.EnsureEligibleForRequestAsync(
                customerId,
                cancellationToken);

            var geographicStatus =
                DetermineGeographicStatus(request.Stops);

            var keptStopIds = request.Stops
                .Where(stop => stop.Id.HasValue)
                .Select(stop => stop.Id!.Value)
                .ToHashSet();

            var keptLotIds = request.CargoLots
                .Where(lot => lot.Id.HasValue)
                .Select(lot => lot.Id!.Value)
                .ToHashSet();

            // Xóa lô bị bỏ trước khi xử lý các điểm.
            var removedLots = oldLots
                .Where(lot => !keptLotIds.Contains(lot.Id))
                .ToArray();

            dbContext.CargoLots.RemoveRange(removedLots);

            await dbContext.SaveChangesAsync(cancellationToken);

            // SQL không cho đổi loại điểm đang được lô sử dụng.
            // Muốn đổi, thêm điểm mới và chuyển liên kết lô sang đó.
            foreach (var input in request.Stops)
            {
                if (!input.Id.HasValue)
                {
                    continue;
                }

                var stop = stopsById[input.Id.Value];
                var newType = ParseStopType(input.StopType);

                if (stop.StopType != newType
                    && oldLots.Any(lot =>
                        keptLotIds.Contains(lot.Id)
                        && (lot.PickupStopId == stop.Id
                            || lot.DeliveryStopId == stop.Id)))
                {
                    throw new BadRequestException(
                        "Điểm đang được lô hàng sử dụng không được đổi " +
                        "loại lấy/giao. Hãy thêm điểm mới và đổi liên kết lô.");
                }
            }

            // Tránh vi phạm UNIQUE(request_id, sequence_number)
            // khi đổi thứ tự, ví dụ hoán đổi điểm 1 và điểm 2.
            var occupiedNumbers = oldStops
                .Select(stop => stop.SequenceNumber)
                .Concat(request.Stops.Select(stop => stop.SequenceNumber))
                .ToHashSet();

            var temporaryNumber = int.MaxValue;

            foreach (var stop in oldStops)
            {
                while (temporaryNumber > 0
                       && occupiedNumbers.Contains(temporaryNumber))
                {
                    temporaryNumber--;
                }

                if (temporaryNumber <= 0)
                {
                    throw new BadRequestException(
                        "Không còn số thứ tự tạm để cập nhật các điểm.");
                }

                stop.SequenceNumber = temporaryNumber;
                occupiedNumbers.Add(temporaryNumber);
                temporaryNumber--;
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            var stopsByKey = new Dictionary<Guid, RequestStop>();
            var now = timeProvider.GetUtcNow();

            foreach (var input in request.Stops)
            {
                RequestStop stop;

                if (input.Id.HasValue)
                {
                    stop = stopsById[input.Id.Value];
                }
                else
                {
                    stop = new RequestStop
                    {
                        RequestId = id,
                        CreatedAt = now
                    };

                    dbContext.RequestStops.Add(stop);
                }

                var locationChanged = stop.Address != input.Address.Trim()
                    || stop.Latitude != input.Latitude || stop.Longitude != input.Longitude;
                if (!string.IsNullOrEmpty(input.LocationConfirmationToken))
                    stop.LocationConfirmedAt = locationConfirmation.Validate(input);
                else if (locationChanged) stop.LocationConfirmedAt = null;
                ApplyStopInput(stop, input);
                stopsByKey.Add(input.ClientKey, stop);
            }

            // Điểm mới được cấp ID trước khi lô tham chiếu đến.
            await dbContext.SaveChangesAsync(cancellationToken);

            var newLots = new List<CargoLot>();
            var lotsByKey = new Dictionary<Guid, CargoLot>();

            foreach (var input in request.CargoLots)
            {
                CargoLot lot;

                if (input.Id.HasValue)
                {
                    lot = lotsById[input.Id.Value];
                }
                else
                {
                    lot = new CargoLot
                    {
                        RequestId = id,
                        CargoCode = TemporaryCode(),
                        CreatedAt = now
                    };

                    dbContext.CargoLots.Add(lot);
                    newLots.Add(lot);
                }

                var pickup = stopsByKey[input.PickupStopKey];
                var delivery = stopsByKey[input.DeliveryStopKey];

                lot.PickupStop = pickup;
                lot.DeliveryStop = delivery;
                lot.PickupStopId = pickup.Id;
                lot.DeliveryStopId = delivery.Id;

                lot.CargoName = input.CargoName.Trim();
                lot.Quantity = input.Quantity!.Value;
                lot.Unit = input.Unit.Trim();
                lot.WeightKg = input.WeightKg!.Value;
                // Preserve the stored legacy volume when a current client edits other fields.
                lot.DeclaredValue = input.DeclaredValue;
                lot.HandlingNote = NormalizeOptional(input.HandlingNote);
                lotsByKey.Add(input.ClientKey, lot);
            }

            // Chuyển liên kết lô trước khi xóa điểm cũ.
            await dbContext.SaveChangesAsync(cancellationToken);

            foreach (var lot in newLots)
            {
                lot.CargoCode = BuildCode("LOT", lot.Id);
            }

            var removedStops = oldStops
                .Where(stop => !keptStopIds.Contains(stop.Id))
                .ToArray();

            dbContext.RequestStops.RemoveRange(removedStops);

            entity.CustomerId = customerId;
            entity.FrameworkAgreementId = nextFrameworkAgreementId;
            entity.TotalWeightKg = totalWeight;
            entity.GeographicStatus = geographicStatus;
            entity.GeographicOverrideReason = null;
            entity.RequestedPickupAt =
                request.RequestedPickupAt?.ToUniversalTime();
            entity.RequestedDeliveryAt =
                request.RequestedDeliveryAt?.ToUniversalTime();

            // Buộc UPDATE Request kể cả khi chỉ thay điểm/lô,
            // để trigger tăng RowVersion của cả aggregate.
            dbContext.Entry(entity)
                .Property(item => item.Status)
                .IsModified = true;

            await dbContext.SaveChangesAsync(cancellationToken);

            var afterStops=await dbContext.RequestStops.AsNoTracking().Where(s=>s.RequestId==id).ToArrayAsync(cancellationToken);
            var afterLots=await dbContext.CargoLots.AsNoTracking().Where(l=>l.RequestId==id).ToArrayAsync(cancellationToken);
            if(beforePricing!=PricingFingerprint(afterStops,afterLots))
                await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE public.quotations SET route_price_basis=jsonb_set(route_price_basis,ARRAY['NeedsReprice']::text[],'true'::jsonb)
                    WHERE request_id={id} AND status='DRAFT' AND route_price_basis IS NOT NULL
                    """,cancellationToken);
            var result = await readService.GetByIdAsync(
                id,
                cancellationToken);
            result = Correlate(result, stopsByKey, lotsByKey);

            WriteAudit(result, "REQUEST_DRAFT_UPDATED", beforeVersion, "Draft");
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException(
                "Yêu cầu đã thay đổi trong lúc lưu. " +
                "Toàn bộ cập nhật đã được hủy; vui lòng tải lại.");
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException)
        {
            var postgres = (PostgresException)exception.InnerException!;

            if (postgres.SqlState is "23505" or "40P01" or "55P03")
            {
                throw new ConflictException(
                    "Cập nhật gặp dữ liệu trùng hoặc xung đột đồng thời. " +
                    "Toàn bộ cập nhật đã được hủy.");
            }

            if (postgres.SqlState is "23503" or "23514" or "23502"
                or "P0001"
                || postgres.SqlState.StartsWith(
                    "P1", StringComparison.Ordinal))
            {
                throw new BadRequestException(
                    "Cập nhật vi phạm ràng buộc dữ liệu hoặc liên kết " +
                    "đang được sử dụng. Toàn bộ cập nhật đã được hủy.");
            }

            throw;
        }
        catch (PostgresException exception)
            when (exception.SqlState is "40P01" or "55P03")
        {
            throw new ConflictException(
                "Dữ liệu đang được thao tác đồng thời. " +
                "Toàn bộ cập nhật đã được hủy; vui lòng thử lại.");
        }
    }

    private static string PricingFingerprint(IEnumerable<RequestStop> stops,IEnumerable<CargoLot> lots) =>
        Logistics.Infrastructure.Quotations.QuotationCommandRunner.PayloadHash(new {
            Stops=stops.OrderBy(s=>s.Id).Select(s=>new {s.Id,s.StopType,s.SequenceNumber,s.Address,s.Latitude,s.Longitude,s.HandlingProvider}),
            Lots=lots.OrderBy(l=>l.Id).Select(l=>new {l.Id,l.WeightKg,l.PickupStopId,l.DeliveryStopId}) });
    private static StopType ParseStopType(string value)
    {
        return value == "PICKUP"
            ? StopType.Pickup
            : StopType.Delivery;
    }

    private static void ApplyStopInput(
        RequestStop stop,
        RequestStopInput input)
    {
        stop.StopType = ParseStopType(input.StopType);
        stop.SequenceNumber = input.SequenceNumber;
        stop.HandlingProvider = input.HandlingProvider;
        stop.ContactName = input.ContactName.Trim();
        stop.ContactPhone = input.ContactPhone.Trim();
        stop.Address = input.Address.Trim();
        stop.Latitude = input.Latitude!.Value;
        stop.Longitude = input.Longitude!.Value;
        stop.Note = NormalizeOptional(input.Note);
    }
}
