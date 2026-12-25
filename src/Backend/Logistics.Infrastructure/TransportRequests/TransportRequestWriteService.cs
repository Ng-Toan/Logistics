using System.Data;
using System.Globalization;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Infrastructure.Staff;
using Logistics.Application.Customers;
using Logistics.Application.Geospatial;
using Logistics.Application.Notifications;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.TransportRequests;

public sealed partial class TransportRequestWriteService(
    LogisticsDbContext dbContext,
    ICustomerService customerService,
    ITransportRequestReadService readService,
    IServiceAreaValidator serviceAreaValidator,
    TimeProvider timeProvider,
    IRequestLocationConfirmationService locationConfirmation,
    IStaffWorkflowActor? actor = null,
    INotificationWriter? notifications = null)
    : ITransportRequestWriteService, ICoordinatedDraftWriter
{
    private void WriteAudit(TransportRequestDetailResponse result, string action,
        long? beforeVersion = null, string? beforeStatus = null) =>
        StaffScope.Audit(dbContext, actor, timeProvider.GetUtcNow(), "TRANSPORT_REQUEST", result.Request.Id, action,
            new { beforeVersion, beforeStatus, afterVersion = result.Request.RowVersion, afterStatus = result.Request.Status });

    private const decimal MaximumTotal = 99999999999.999m;

    public async Task<TransportRequestDetailResponse> CreateDraftAsync(
        CreateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default)
        => await CreateDraftCoordinatedAsync(request, null, null, cancellationToken);

    // Callbacks participate in this service's transaction; callers never open a nested transaction.
    async Task<TransportRequestDetailResponse> ICoordinatedDraftWriter.CreateDraftCoordinatedAsync(
        CreateTransportRequestDraftRequest request, Func<CancellationToken, Task>? before,
        Func<TransportRequestDetailResponse, CancellationToken, Task>? complete, CancellationToken cancellationToken)
        => await CreateDraftCoordinatedAsync(request, before, complete, cancellationToken);

    private async Task<TransportRequestDetailResponse> CreateDraftCoordinatedAsync(
        CreateTransportRequestDraftRequest request,
        Func<CancellationToken, Task>? before,
        Func<TransportRequestDetailResponse, CancellationToken, Task>? complete,
        CancellationToken cancellationToken)
    {
        // Kiểm cả yêu cầu, từng điểm và từng lô.
        var errors = TransportRequestDraftValidator.Validate(request, timeProvider);

        if (errors.Count > 0)
        {
            throw new ValidationException(errors);
        }

        var totalWeight = CalculateTotalWeight(request.CargoLots);

        // Kiểm vùng bằng thành phần hiện có.
        // Đây không phải xác nhận địa điểm giao nhận.
        var geographicStatus = DetermineGeographicStatus(request.Stops);

        await using var transaction =
            await dbContext.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken);

        try
        {
            if (before is not null) await before(cancellationToken);
            var customerId = request.CustomerId!.Value;
            long? frameworkAgreementId = null;

            if (request.UseFrameworkAgreement)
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
                if (request.Stops.Any(s => s.HandlingProvider is not ("CUSTOMER" or "COMPANY")))
                {
                    throw new BadRequestException("Đơn theo hợp đồng nguyên tắc phải chọn bên bốc/dỡ cho toàn bộ điểm dừng.");
                }
                frameworkAgreementId = agreement.Id;
            }
            else
            {
                // Giữ Customer ổn định trong lúc tạo Request.
                // Một phiên khác không thể đổi email hoặc ngừng sử dụng
                // Customer cho đến khi transaction này kết thúc.
                var customers = await LockCustomerForShareAsync(customerId, cancellationToken);
                if (customers is null)
                {
                    throw new NotFoundException(
                        "Không tìm thấy khách hàng.");
                }
            }

            // Tái sử dụng kiểm tra nghiệp vụ đã có từ LOG-20.
            await customerService.EnsureEligibleForRequestAsync(
                customerId,
                cancellationToken);

            var now = timeProvider.GetUtcNow();

            var entity = new TransportRequest
            {
                // Mã tạm chỉ tồn tại trong transaction.
                // Sau khi database cấp ID sẽ thay bằng mã chính thức.
                RequestCode = TemporaryCode(),
                CustomerId = customerId,
                FrameworkAgreementId = frameworkAgreementId,
                CreatedByAccountId = actor?.AccountId,
                ParentRequestId = null,
                RequestType = TransportRequestType.Normal,
                SourceType = request.SourceType == "Excel" ? TransportRequestSourceType.Excel : TransportRequestSourceType.Manual,
                Status = TransportRequestStatus.Draft,
                TotalWeightKg = totalWeight,
                // TotalVolumeM3 uses the legacy schema default; it is not a measured total.
                GeographicStatus = geographicStatus,
                GeographicOverrideReason = null,
                RequestedPickupAt =
                    request.RequestedPickupAt?.ToUniversalTime(),
                RequestedDeliveryAt =
                    request.RequestedDeliveryAt?.ToUniversalTime(),
                CreatedAt = now,
                UpdatedAt = now
            };

            // Nối ClientKey trong form với entity điểm.
            var stopsByKey = new Dictionary<Guid, RequestStop>();

            foreach (var input in request.Stops
                         .OrderBy(stop => stop.SequenceNumber))
            {
                var stop = new RequestStop
                {
                    LocationConfirmedAt = string.IsNullOrEmpty(input.LocationConfirmationToken)
                        ? null : locationConfirmation.Validate(input),
                    StopType = input.StopType == "PICKUP"
                        ? StopType.Pickup
                        : StopType.Delivery,
                    SequenceNumber = input.SequenceNumber,
                    HandlingProvider = input.HandlingProvider,
                    ContactName = input.ContactName.Trim(),
                    ContactPhone = input.ContactPhone.Trim(),
                    Address = input.Address.Trim(),
                    Latitude = input.Latitude!.Value,
                    Longitude = input.Longitude!.Value,
                    Note = NormalizeOptional(input.Note),
                    CreatedAt = now
                };

                entity.Stops.Add(stop);
                stopsByKey.Add(input.ClientKey, stop);
            }

            dbContext.TransportRequests.Add(entity);

            // Lưu lần 1: PostgreSQL cấp ID Request và các điểm.
            // Transaction chưa commit.
            await dbContext.SaveChangesAsync(cancellationToken);

            entity.RequestCode = BuildCode("REQ", entity.Id);

            var lots = new List<CargoLot>();
            var lotsByKey = new Dictionary<Guid, CargoLot>();

            foreach (var input in request.CargoLots)
            {
                var pickup = stopsByKey[input.PickupStopKey];
                var delivery = stopsByKey[input.DeliveryStopKey];

                var lot = new CargoLot
                {
                    RequestId = entity.Id,
                    PickupStopId = pickup.Id,
                    DeliveryStopId = delivery.Id,
                    OriginCargoLotId = null,
                    CargoCode = TemporaryCode(),
                    CargoName = input.CargoName.Trim(),
                    Quantity = input.Quantity!.Value,
                    Unit = input.Unit.Trim(),

                    // Khối lượng là tổng của cả lô.
                    WeightKg = input.WeightKg!.Value,
                    // New records no longer collect legacy volume.
                    DeclaredValue = input.DeclaredValue,
                    HandlingNote = NormalizeOptional(input.HandlingNote),

                    SupplementSource = null,
                    SupplierStockConfirmedAt = null,
                    CreatedAt = now
                };

                entity.CargoLots.Add(lot);
                lots.Add(lot);
                lotsByKey.Add(input.ClientKey, lot);
            }

            // Lưu lần 2: cập nhật mã Request và cấp ID các lô.
            await dbContext.SaveChangesAsync(cancellationToken);

            foreach (var lot in lots)
            {
                lot.CargoCode = BuildCode("LOT", lot.Id);
            }

            // Lưu lần 3: cập nhật mã lô chính thức.
            await dbContext.SaveChangesAsync(cancellationToken);

            // Đọc kết quả ngay trong transaction.
            // Nếu bước đọc lỗi thì vẫn chưa commit dữ liệu.
            var result = await readService.GetByIdAsync(
                entity.Id,
                cancellationToken);
            result = Correlate(result, stopsByKey, lotsByKey);

            WriteAudit(result, "REQUEST_DRAFT_CREATED");
            if (complete is not null) await complete(result, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException(
                "Dữ liệu đã thay đổi trong lúc lưu. " +
                "Vui lòng tải lại và kiểm tra trước khi thử lại.");
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException
            {
                SqlState: "23505"
            })
        {
            throw new ConflictException(
                "Mã yêu cầu hoặc mã lô hàng bị trùng. " +
                "Toàn bộ thao tác tạo đã được hủy.");
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException
            {
                SqlState: "23503" or "23514" or "23502"
            })
        {
            throw new BadRequestException(
                "Dữ liệu yêu cầu không thỏa ràng buộc database. " +
                "Toàn bộ thao tác tạo đã được hủy.");
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException
            {
                SqlState: "40P01" or "55P03"
            })
        {
            throw new ConflictException(
                "Dữ liệu đang được thao tác đồng thời. " +
                "Toàn bộ thao tác tạo đã được hủy; vui lòng thử lại.");
        }
        catch (PostgresException exception)
            when (exception.SqlState is "40P01" or "55P03")
        {
            throw new ConflictException(
                "Dữ liệu đang được thao tác đồng thời. " +
                "Toàn bộ thao tác tạo đã được hủy; vui lòng thử lại.");
        }

        // Khi lỗi thoát khỏi phương thức, transaction chưa commit
        // được DisposeAsync và rollback.
    }

    private GeographicStatus DetermineGeographicStatus(
        IReadOnlyList<RequestStopInput> stops)
    {
        var hasOutsidePoint = false;

        foreach (var stop in stops)
        {
            var coordinate = new GeoCoordinate(
                (double)stop.Latitude!.Value,
                (double)stop.Longitude!.Value);

            var check = serviceAreaValidator.Validate(coordinate);

            if (!check.IsInServiceArea.HasValue)
            {
                // Schema hiện không có trạng thái UNKNOWN.
                // Không ghi IN_AREA khi chưa xác định được vùng.
                throw new GeoProviderException(
                    GeoFailure.ServiceAreaUnavailable);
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

    internal static decimal CalculateTotalWeight(
        IReadOnlyList<CargoLotInput> lots)
    {
        decimal weight = 0;

        foreach (var lot in lots)
        {
            weight += lot.WeightKg!.Value;

            if (weight > MaximumTotal)
            {
                throw new ValidationException(
                    new Dictionary<string, string[]>
                    {
                        ["CargoLots"] =
                        [
                            "Tổng khối lượng vượt " +
                            "giới hạn numeric(14,3) của database."
                        ]
                    });
            }
        }

        return weight;
    }

    private static string BuildCode(string prefix, long id)
    {
        return prefix + id.ToString(
            "D6",
            CultureInfo.InvariantCulture);
    }

    private static string TemporaryCode()
    {
        // 30 ký tự, phù hợp giới hạn mã trong SQL.
        return "TMP" + Guid.NewGuid().ToString("N")[..27];
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim();
    }

    private static TransportRequestDetailResponse Correlate(TransportRequestDetailResponse result,
        IReadOnlyDictionary<Guid, RequestStop> stops, IReadOnlyDictionary<Guid, CargoLot> lots)
    {
        var stopKeys = stops.ToDictionary(p => p.Value.Id, p => p.Key);
        var lotKeys = lots.ToDictionary(p => p.Value.Id, p => p.Key);
        return TransportRequestResponseCorrelation.Apply(result, stopKeys, lotKeys);
    }
}
