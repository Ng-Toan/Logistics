using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Infrastructure.Staff;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace Logistics.Infrastructure.TransportRequests;

public sealed class TransportRequestReadService(LogisticsDbContext dbContext, TimeProvider? timeProvider = null, IStaffWorkflowActor? actor = null,
    ILogger<TransportRequestReadService>? logger = null)
    : ITransportRequestReadService
{
    public async Task<TransportRequestPageResponse> GetPageAsync(
        TransportRequestListQuery query, CancellationToken cancellationToken = default)
    {
        if (query.Page < 1 || query.PageSize is < 1 or > 100)
            throw new BadRequestException("Phân trang không hợp lệ.");
        var elapsed = Stopwatch.StartNew();
        await using var snapshot=await RequestFulfillmentService.ReadSnapshotAsync(dbContext,cancellationToken);
        // The fulfillment evidence query incurs seconds of JIT compilation even for a tiny page.
        // Only tune this owned read transaction; disposal restores the pooled connection's setting.
        if (snapshot is not null)
            await dbContext.Database.ExecuteSqlRawAsync("SET LOCAL jit = off", cancellationToken);
        var source = dbContext.TransportRequests.Active().ForStaff(actor).AsNoTracking();
        source=query.Scope switch
        {
            null or "All"=>source,
            "Roots"=>source.Where(r=>r.RequestType==TransportRequestType.Normal&&r.ParentRequestId==null),
            "Redeliveries"=>source.Where(r=>r.RequestType==TransportRequestType.Redelivery),
            _=>throw new BadRequestException("Phạm vi danh sách không hợp lệ.")
        };
        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            if (!Enum.TryParse<TransportRequestStatus>(query.Status, out var status)
                || !Enum.IsDefined(status)) throw new BadRequestException("Trạng thái không hợp lệ.");
            source = source.Where(r => r.Status == status);
        }
        if (query.CustomerId.HasValue) source = source.Where(r => r.CustomerId == query.CustomerId.Value);
        var search = query.Search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(search))
            source = source.Where(r => r.RequestCode.ToLower().Contains(search) || r.Customer.CustomerName.ToLower().Contains(search));
        var total = await source.LongCountAsync(cancellationToken);
        var countMs = elapsed.ElapsedMilliseconds;
        var offset = (long)(query.Page - 1) * query.PageSize;
        if (offset > int.MaxValue) return new([], total, query.Page, query.PageSize);
        var rows = await source.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Skip((int)offset).Take(query.PageSize).Select(r => new
            {
                Request = r, CustomerName = r.Customer.CustomerName,
                FrameworkAgreementNumber = r.FrameworkAgreement != null ? r.FrameworkAgreement.AgreementNumber : null,
                Pickups = r.Stops.Count(s => s.StopType == StopType.Pickup),
                Deliveries = r.Stops.Count(s => s.StopType == StopType.Delivery), Lots = r.CargoLots.Count()
            }).ToListAsync(cancellationToken);
        var pageMs = elapsed.ElapsedMilliseconds - countMs;
        var progress=await RequestFulfillmentService.LoadAsync(dbContext,rows.Select(r=>r.Request.Id).ToArray(),actor,cancellationToken);
        logger?.LogInformation("Transport request list read: {ElapsedMs} ms; count/snapshot {CountMs} ms; page {PageMs} ms; fulfillment {FulfillmentMs} ms; rows {RowCount}.",
            elapsed.ElapsedMilliseconds, countMs, pageMs, elapsed.ElapsedMilliseconds - countMs - pageMs, rows.Count);
        return new(rows.Select(r => Summary(r.Request, r.CustomerName, r.Pickups, r.Deliveries, r.Lots,progress.GetValueOrDefault(r.Request.Id), r.FrameworkAgreementNumber)).ToArray(),
            total, query.Page, query.PageSize);
    }
    public async Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(
        CancellationToken cancellationToken = default)
    {
        await using var snapshot=await RequestFulfillmentService.ReadSnapshotAsync(dbContext,cancellationToken);
        var rows = await dbContext.TransportRequests.Active().ForStaff(actor).AsNoTracking()
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Select(r => new
            {
                Request = r, CustomerName = r.Customer.CustomerName,
                FrameworkAgreementNumber = r.FrameworkAgreement != null ? r.FrameworkAgreement.AgreementNumber : null,
                Pickups = r.Stops.Count(s => s.StopType == StopType.Pickup),
                Deliveries = r.Stops.Count(s => s.StopType == StopType.Delivery),
                Lots = r.CargoLots.Count()
            }).ToListAsync(cancellationToken);
        var progress=await RequestFulfillmentService.LoadAsync(dbContext,rows.Select(r=>r.Request.Id).ToArray(),actor,cancellationToken);
        return rows.Select(r => Summary(r.Request, r.CustomerName,
            r.Pickups, r.Deliveries, r.Lots,progress.GetValueOrDefault(r.Request.Id), r.FrameworkAgreementNumber)).ToArray();
    }

    public async Task<TransportRequestDetailResponse> GetByIdAsync(
        long id, CancellationToken cancellationToken = default)
    {
        // A single SQL statement reads the aggregate from one database snapshot.
        await using var snapshot=await RequestFulfillmentService.ReadSnapshotAsync(dbContext,cancellationToken);
        var request = await dbContext.TransportRequests.Active().ForStaff(actor).AsNoTracking().AsSingleQuery()
            .Include(r => r.Customer).Include(r => r.FrameworkAgreement).Include(r => r.Stops).Include(r => r.CargoLots)
            .SingleOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
        var progress=(await RequestFulfillmentService.LoadAsync(dbContext,[id],actor,cancellationToken))[id];
        return new(
            Summary(request, request.Customer.CustomerName,
                request.Stops.Count(s => s.StopType == StopType.Pickup),
                request.Stops.Count(s => s.StopType == StopType.Delivery), request.CargoLots.Count,progress,
                request.FrameworkAgreement?.AgreementNumber),
            request.Customer.Email, request.Customer.IsActive,
            request.Customer.EmailVerifiedAt.HasValue, request.ParentRequestId,
            request.Stops.Count == 0 ? "NotEvaluated" : request.GeographicStatus.ToString(), request.GeographicOverrideReason,
            request.RequestedPickupAt, request.RequestedDeliveryAt,
            request.Stops.OrderBy(s => s.SequenceNumber).ThenBy(s => s.Id)
                .Select(s => new RequestStopResponse(s.Id, s.SupplierId, s.StopType.ToString(),
                    s.SequenceNumber, s.ContactName, s.ContactPhone, s.Address, s.Latitude,
                    s.Longitude, s.WindowStartAt, s.WindowEndAt, s.Note, s.LocationConfirmedAt, HandlingProvider: s.HandlingProvider)).ToArray(),
            request.CargoLots.OrderBy(c => c.Id)
                .Select(c => new CargoLotResponse(c.Id, c.CargoCode, c.CargoName,
                    c.PickupStopId, c.DeliveryStopId, c.Quantity, c.Unit, c.WeightKg,
                    c.VolumeM3, c.DeclaredValue, c.HandlingNote)).ToArray())
        {
            ReviewWarnings = TransportRequestReviewRules.Warnings(request, (timeProvider ?? TimeProvider.System).GetUtcNow()),
            FrameworkPriceBasisJson = request.FrameworkPriceBasisJson,
            FrameworkRouteBasis = Logistics.Infrastructure.Quotations.QuotationPricingService.ReadBasis(request.FrameworkPriceBasisJson)
        };
    }

    private static TransportRequestSummaryResponse Summary(TransportRequest r,
        string customerName, int pickups, int deliveries, int lots,RequestFulfillment? progress=null,
        string? frameworkAgreementNumber = null) => new(
        r.Id, r.RequestCode, r.CustomerId, customerName, r.Status.ToString(),
        r.SourceType.ToString(), r.RequestType.ToString(), r.TotalWeightKg,
        r.TotalVolumeM3, pickups, deliveries, lots, r.RowVersion, r.CreatedAt, r.UpdatedAt)
        {
            ApprovedAt = r.ApprovedAt,
            RejectedAt = r.RejectedAt,
            RejectionReason = r.RejectionReason,
            Fulfillment = progress,
            FrameworkAgreementId = r.FrameworkAgreementId,
            FrameworkAgreementNumber = frameworkAgreementNumber,
            SourceTemplateId = r.SourceTemplateId,
            AgreedTotalAmount = r.AgreedTotalAmount,
            PricingVehicleTypeId = r.PricingVehicleTypeId,
            FrameworkPricedAt = r.FrameworkPricedAt
        };
}
