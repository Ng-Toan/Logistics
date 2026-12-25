using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripExecutionService(LogisticsDbContext db, TimeProvider clock,
    IOptions<CompanyHandoverOptions> company, ExecutionFileStore files,
    Logistics.Application.Geospatial.IRoutingService? routing = null,
    IOptionsMonitor<GpsSimulationOptions>? simulation = null,
    Microsoft.Extensions.Caching.Memory.IMemoryCache? routeCache = null,
    Logistics.Application.Settings.ISystemSettingsReader? settings = null) : ITripExecutionService
{
    private async Task<Account> ActorAsync(long id, CancellationToken ct)
    {
        var a = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        if (a is null || a.Status != AccountStatus.Active || a.MustChangePassword)
            throw new ForbiddenException("Phiên không còn quyền sử dụng.");
        return a;
    }
    private async Task<Trip> AccessAsync(long actor, long id, bool writing, CancellationToken ct)
    {
        var account = await ActorAsync(actor, ct);
        var trip = await db.Trips.Include(t => t.Request).ThenInclude(r => r.Customer)
            .SingleOrDefaultAsync(t => t.Id == id, ct) ?? throw new NotFoundException("Không tìm thấy chuyến.");
        // A previous read in this scoped context may predate an Admin termination.
        await db.Entry(trip).ReloadAsync(ct);
        if (account.Role == AccountRole.Driver)
        {
            if (!await db.TripAssignments.AnyAsync(a => a.TripId == id && a.Driver.AccountId == actor
                && ((a.IsCurrent && trip.CurrentDriverId == a.DriverId) || (trip.WorkCompletedAt != null && a.EndedAt == trip.WorkCompletedAt)
                    || (trip.Status==TripStatus.Failed&&a.StartedAt!=null&&a.EndedAt!=null)), ct))
                throw new NotFoundException("Không tìm thấy chuyến.");
            if (writing && !await db.TripAssignments.AnyAsync(a => a.TripId == id && a.IsCurrent
                && a.DriverId == trip.CurrentDriverId && a.Driver.AccountId == actor
                && a.Driver.EmploymentStatus == DriverEmploymentStatus.Active, ct))
                throw new ForbiddenException("Không còn phân công hợp lệ cho chuyến.");
        }
        else if (account.Role == AccountRole.Staff)
        {
            if (writing || trip.Request.CreatedByAccountId != actor)
                throw new ForbiddenException("Không có quyền trên chuyến này.");
        }
        else if (account.Role != AccountRole.Admin) throw new ForbiddenException("Không có quyền.");
        return trip;
    }
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private IQueryable<Trip> DriverOwnedTrips(long actor) =>
        db.Trips.AsNoTracking().Where(t => db.TripAssignments.Any(a =>
            a.TripId == t.Id
            && a.Driver.AccountId == actor
            && ((a.IsCurrent && t.CurrentDriverId == a.DriverId)
                || (t.WorkCompletedAt != null && a.EndedAt == t.WorkCompletedAt)
                || (t.Status == TripStatus.Failed && a.StartedAt != null && a.EndedAt != null))));

    internal static string ComputeDeliveryOutcome(
        TripStatus status,
        IReadOnlyCollection<(long Id, decimal Quantity, decimal WeightKg)> lots,
        IReadOnlyCollection<(long Id, StopType StopType)> stops,
        IReadOnlyCollection<(long TripStopId, long CargoLotId, decimal? ActualQuantity, decimal? ActualWeightKg)> results)
    {
        var deliveryStopIds = stops.Where(s => s.StopType == StopType.Delivery).Select(s => s.Id).ToHashSet();
        bool MissingDeliveryResult(long lotId) => !results.Any(r =>
            r.CargoLotId == lotId
            && r.ActualQuantity != null
            && r.ActualWeightKg != null
            && deliveryStopIds.Contains(r.TripStopId));

        if (status != TripStatus.Failed && (lots.Count == 0 || lots.Any(l => MissingDeliveryResult(l.Id))))
        {
            return "Unknown";
        }

        decimal DeliveredSum(long lotId, bool weight) => results
            .Where(r => r.CargoLotId == lotId && deliveryStopIds.Contains(r.TripStopId))
            .Sum(r => (weight ? r.ActualWeightKg : r.ActualQuantity) ?? 0m);

        if (lots.Any(l => DeliveredSum(l.Id, false) > 0m || DeliveredSum(l.Id, true) > 0m))
        {
            return lots.All(l => DeliveredSum(l.Id, false) == l.Quantity && DeliveredSum(l.Id, true) == l.WeightKg)
                ? "Full"
                : "Partial";
        }

        if (status == TripStatus.Failed)
        {
            return "None";
        }

        return lots.Count == 0 || lots.Any(l => MissingDeliveryResult(l.Id))
            ? "Unknown"
            : "None";
    }

    public async Task<IReadOnlyList<ExecutionProgress>> ListAsync(long actor, CancellationToken ct)
    {
        var account = await ActorAsync(actor, ct);
        var query = db.Trips.AsNoTracking();
        if (account.Role == AccountRole.Driver)
            query = DriverOwnedTrips(actor);
        else if (account.Role == AccountRole.Staff) query = query.Where(t => t.Request.CreatedByAccountId == actor);
        else if (account.Role != AccountRole.Admin) throw new ForbiddenException("Không có quyền.");
        var ids = await query.OrderByDescending(t => t.Id).Take(100).Select(t => t.Id).ToListAsync(ct);
        var result = new List<ExecutionProgress>();
        foreach (var id in ids) result.Add(await ReadAsync(actor, id, ct));
        return result;
    }

    public async Task<DriverTripHistoryPage> HistoryAsync(long actor, DriverTripHistoryQuery query, CancellationToken ct)
    {
        if (query.Page < 1 || query.PageSize is < 1 or > 50)
        {
            throw new BadRequestException("Trang phải lớn hơn hoặc bằng 1 và số dòng mỗi trang từ 1 đến 50.");
        }

        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(VietnamOffset).DateTime);
        DateOnly effectiveFrom;
        DateOnly effectiveTo;
        if (!query.FromDate.HasValue && !query.ToDate.HasValue)
        {
            effectiveTo = today;
            effectiveFrom = today.AddDays(-89);
        }
        else if (query.FromDate.HasValue && !query.ToDate.HasValue)
        {
            effectiveFrom = query.FromDate.Value;
            effectiveTo = today;
        }
        else if (!query.FromDate.HasValue && query.ToDate.HasValue)
        {
            effectiveTo = query.ToDate.Value;
            var minAllowed = new DateOnly(2000, 1, 1);
            if (effectiveTo >= minAllowed)
            {
                var candidateFrom = effectiveTo.AddDays(-89);
                effectiveFrom = candidateFrom < minAllowed ? minAllowed : candidateFrom;
            }
            else
            {
                effectiveFrom = effectiveTo;
            }
        }
        else
        {
            effectiveFrom = query.FromDate!.Value;
            effectiveTo = query.ToDate!.Value;
        }

        if (effectiveFrom.Year is < 2000 or > 2100 || effectiveTo.Year is < 2000 or > 2100)
        {
            throw new BadRequestException("Khoảng ngày lọc phải nằm trong năm từ 2000 đến 2100.");
        }

        if (effectiveFrom > effectiveTo)
        {
            throw new BadRequestException("Ngày bắt đầu không được lớn hơn ngày kết thúc.");
        }

        if (effectiveTo.DayNumber - effectiveFrom.DayNumber > 366)
        {
            throw new BadRequestException("Khoảng ngày lọc tối đa 366 ngày.");
        }

        var normalizedStatus = string.IsNullOrWhiteSpace(query.Status)
            ? "ALL"
            : query.Status.Trim().ToUpperInvariant();

        TripStatus[]? allowedStatuses = normalizedStatus switch
        {
            "ALL" => null,
            "ACTIVE" => [TripStatus.Assigned, TripStatus.InProgress, TripStatus.Paused, TripStatus.AwaitingReconciliation],
            "ASSIGNED" => [TripStatus.Assigned],
            "IN_PROGRESS" => [TripStatus.InProgress],
            "PAUSED" => [TripStatus.Paused],
            "AWAITING_RECONCILIATION" => [TripStatus.AwaitingReconciliation],
            "COMPLETED" => [TripStatus.Completed],
            "FAILED" => [TripStatus.Failed],
            _ => throw new BadRequestException("Bộ lọc trạng thái chuyến không hợp lệ.")
        };

        var fromUtc = new DateTimeOffset(effectiveFrom.ToDateTime(TimeOnly.MinValue), VietnamOffset).ToUniversalTime();
        var toExclusiveUtc = new DateTimeOffset(effectiveTo.AddDays(1).ToDateTime(TimeOnly.MinValue), VietnamOffset).ToUniversalTime();

        await using var snapshot = await RequestFulfillmentService.ReadSnapshotAsync(db, ct);
        var account = await ActorAsync(actor, ct);
        if (account.Role != AccountRole.Driver)
        {
            throw new ForbiddenException("Chỉ tài xế mới được xem lịch sử chuyến cá nhân.");
        }

        var filtered = DriverOwnedTrips(actor)
            .Where(t => t.PlannedStartAt >= fromUtc && t.PlannedStartAt < toExclusiveUtc);

        if (allowedStatuses is not null)
        {
            filtered = filtered.Where(t => allowedStatuses.Contains(t.Status));
        }

        var total = await filtered.CountAsync(ct);
        var pageTrips = await filtered
            .OrderByDescending(t => t.ExecutionStartAt ?? t.PlannedStartAt)
            .ThenByDescending(t => t.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(t => new
            {
                t.Id,
                t.TripCode,
                CustomerName = t.Request.Customer.CustomerName,
                t.RequestId,
                t.Status,
                PlannedStartAt = t.ExecutionStartAt ?? t.PlannedStartAt,
                PlannedCompletionAt = t.ExecutionCompletionAt ?? t.PlannedEndAt,
                t.ActualStartAt,
                t.WorkCompletedAt
            })
            .ToListAsync(ct);

        if (pageTrips.Count == 0)
        {
            return new DriverTripHistoryPage([], total, query.Page, query.PageSize, effectiveFrom, effectiveTo, normalizedStatus);
        }

        var tripIds = pageTrips.Select(t => t.Id).ToArray();
        var requestIds = pageTrips.Select(t => t.RequestId).Distinct().ToArray();

        var stops = await db.TripStops.AsNoTracking()
            .Where(s => tripIds.Contains(s.TripId))
            .Select(s => new { s.Id, s.TripId, s.StopType, s.PlannedSequence, s.Status, s.Address })
            .ToListAsync(ct);

        var stopIds = stops.Select(s => s.Id).ToArray();

        var lots = await db.CargoLots.AsNoTracking()
            .Where(l => requestIds.Contains(l.RequestId))
            .Select(l => new { l.Id, l.RequestId, l.Quantity, l.WeightKg })
            .ToListAsync(ct);

        var results = stopIds.Length == 0
            ? []
            : await db.StopCargoResults.AsNoTracking()
                .Where(r => stopIds.Contains(r.TripStopId))
                .Select(r => new { r.TripStopId, r.CargoLotId, r.ActualQuantity, r.ActualWeightKg })
                .ToListAsync(ct);

        var handovers = await db.ReturnHandovers.AsNoTracking()
            .Where(h => tripIds.Contains(h.TripId))
            .Select(h => new { h.Id, h.TripId })
            .ToListAsync(ct);

        var handoverIds = handovers.Select(h => h.Id).ToArray();

        var attachments = (stopIds.Length == 0 && handoverIds.Length == 0)
            ? []
            : await db.Attachments.AsNoTracking()
                .Where(a => (a.EntityType == AttachmentEntityType.TripStop && stopIds.Contains(a.EntityId))
                    || (a.EntityType == AttachmentEntityType.ReturnHandover && handoverIds.Contains(a.EntityId)))
                .Select(a => new { a.EntityType, a.EntityId })
                .ToListAsync(ct);

        var stopsByTrip = stops.GroupBy(s => s.TripId).ToDictionary(g => g.Key, g => g.ToArray());
        var lotsByRequest = lots.GroupBy(l => l.RequestId).ToDictionary(g => g.Key, g => g.ToArray());
        var resultsByStop = results.GroupBy(r => r.TripStopId).ToDictionary(g => g.Key, g => g.ToArray());
        var handoverByTrip = handovers.GroupBy(h => h.TripId).ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToHashSet());
        var stopAttachmentCounts = attachments
            .Where(a => a.EntityType == AttachmentEntityType.TripStop)
            .GroupBy(a => a.EntityId)
            .ToDictionary(g => g.Key, g => g.Count());
        var handoverAttachmentCounts = attachments
            .Where(a => a.EntityType == AttachmentEntityType.ReturnHandover)
            .GroupBy(a => a.EntityId)
            .ToDictionary(g => g.Key, g => g.Count());

        var items = new List<DriverTripHistoryItem>(pageTrips.Count);
        foreach (var t in pageTrips)
        {
            var tripStops = stopsByTrip.GetValueOrDefault(t.Id) ?? [];
            var tripLots = lotsByRequest.GetValueOrDefault(t.RequestId) ?? [];
            var tripResults = tripStops
                .SelectMany(s => resultsByStop.GetValueOrDefault(s.Id) ?? [])
                .Select(r => (r.TripStopId, r.CargoLotId, r.ActualQuantity, r.ActualWeightKg))
                .ToArray();
            var tripStopDtos = tripStops.Select(s => (s.Id, s.StopType)).ToArray();
            var tripLotDtos = tripLots.Select(l => (l.Id, l.Quantity, l.WeightKg)).ToArray();
            var outcome = ComputeDeliveryOutcome(t.Status, tripLotDtos, tripStopDtos, tripResults);

            var firstPickup = tripStops
                .Where(s => s.StopType == StopType.Pickup)
                .OrderBy(s => s.PlannedSequence)
                .Select(s => s.Address)
                .FirstOrDefault();

            var lastDelivery = tripStops
                .Where(s => s.StopType == StopType.Delivery)
                .OrderBy(s => s.PlannedSequence)
                .Select(s => s.Address)
                .LastOrDefault();

            var stopEvidence = tripStops.Sum(s => stopAttachmentCounts.GetValueOrDefault(s.Id));
            var handoverEvidence = handoverByTrip.TryGetValue(t.Id, out var hIds)
                ? hIds.Sum(hId => handoverAttachmentCounts.GetValueOrDefault(hId))
                : 0;

            items.Add(new DriverTripHistoryItem(
                t.Id,
                t.TripCode,
                t.CustomerName,
                t.Status.ToString(),
                outcome,
                t.PlannedStartAt,
                t.PlannedCompletionAt,
                t.ActualStartAt,
                t.WorkCompletedAt,
                tripStops.Count(s => s.Status == TripStopStatus.Completed),
                tripStops.Length,
                firstPickup,
                lastDelivery,
                stopEvidence + handoverEvidence));
        }

        return new DriverTripHistoryPage(items, total, query.Page, query.PageSize, effectiveFrom, effectiveTo, normalizedStatus);
    }
    internal static bool Terminal(TripStop s) => s.Status is TripStopStatus.Completed or TripStopStatus.Partial or TripStopStatus.Failed;
    private Task<bool> FailurePerformerAsync(long trip,long actor,CancellationToken ct)=>db.Database.SqlQuery<bool>($"SELECT EXISTS(SELECT 1 FROM public.trips t JOIN public.trip_assignments a ON a.trip_id=t.trip_id JOIN public.drivers d USING(driver_id) WHERE t.trip_id={trip} AND t.status='FAILED' AND a.ended_at=t.failed_at AND a.started_at IS NOT NULL AND d.account_id={actor} AND d.employment_status='ACTIVE') AS \"Value\"").SingleAsync(ct);
    private static ExecutionFile FileDto(Attachment a) => new(a.Id, a.FileName, a.ContentType, a.FileSizeBytes, a.FileHash);
    public async Task<ExecutionProgress> ReadAsync(long actor, long id, CancellationToken ct)
    {
        var t = await AccessAsync(actor, id, false, ct);
        var stops = await db.TripStops.AsNoTracking().Include(s => s.RequestStop).Where(s => s.TripId == id)
            .OrderBy(s => s.StopType == StopType.Pickup ? 0 : 1).ThenBy(s => s.PlannedSequence).ToListAsync(ct);
        var lots = await db.CargoLots.AsNoTracking().Where(l => l.RequestId == t.RequestId).ToListAsync(ct);
        var stopIds = stops.Select(s => s.Id).ToArray();
        var results = await db.StopCargoResults.AsNoTracking().Where(r => stopIds.Contains(r.TripStopId)).ToListAsync(ct);
        var h = await db.ReturnHandovers.AsNoTracking().SingleOrDefaultAsync(h => h.TripId == id, ct);
        var attachments = await db.Attachments.AsNoTracking().Where(a =>
            (a.EntityType == AttachmentEntityType.TripStop && stopIds.Contains(a.EntityId))
            || (a.EntityType == AttachmentEntityType.ReturnHandover && h != null && a.EntityId == h.Id)).ToListAsync(ct);
        decimal Actual(CargoLot l, StopType kind, bool weight) => results.Where(r => r.CargoLotId == l.Id
            && stops.Any(s => s.Id == r.TripStopId && s.StopType == kind)).Sum(r => (weight ? r.ActualWeightKg : r.ActualQuantity) ?? 0);
        var views = stops.Select(s => new ExecutionStop(s.Id, s.StopType.ToString(), s.Status.ToString(), s.Address,
            s.RequestStop.ContactName, s.RequestStop.ContactPhone, s.Latitude, s.Longitude,
            s.ArrivedAt, s.ServiceStartedAt, s.CompletedAt, s.SkippedNoCargo,
            lots.Where(l => s.StopType == StopType.Pickup ? l.PickupStopId == s.RequestStopId : l.DeliveryStopId == s.RequestStopId)
                .Select(l => { var r = results.SingleOrDefault(r => r.TripStopId == s.Id && r.CargoLotId == l.Id);
                    return new ExecutionCargo(l.Id, l.CargoCode, l.CargoName, l.Unit, l.Quantity, l.WeightKg,
                        Actual(l, StopType.Pickup, false), Actual(l, StopType.Pickup, true), Actual(l, StopType.Delivery, false),
                        Actual(l, StopType.Delivery, true), r?.ActualQuantity, r?.ActualWeightKg, r?.Note); }).ToArray(),
            attachments.Where(a => a.EntityType == AttachmentEntityType.TripStop && a.EntityId == s.Id).Select(FileDto).ToArray())).ToArray();
        ExecutionHandover? handover = null;
        if (h is not null) handover = new(h.Id, h.Status.ToString(), h.CompanyAddress ?? "Hồ sơ lịch sử chưa ghi nhận địa điểm", h.CompanyLatitude, h.CompanyLongitude,
            h.ArrivedAt, h.HandedOverAt, h.ConfirmedAt,
            (await db.ReturnHandoverItems.Where(i => i.ReturnHandoverId == h.Id).ToListAsync(ct))
                .Select(i => new CargoActual(i.CargoLotId, i.Quantity, i.WeightKg??0, i.Reason)).ToArray(),
            attachments.Where(a => a.EntityType == AttachmentEntityType.ReturnHandover && a.EntityId == h.Id).Select(FileDto).ToArray(), h.CompanyAddress is null);
        if(handover is not null&&h is not null)
        {
            var recorded=await RecordingAsync(h.Id,ct);
            handover=handover with{RecordedSource=recorded.Source,RecordedByAccountId=recorded.Actor,
                RecordedByName=recorded.Name,RecordedReason=recorded.Reason,RecordedAt=recorded.At};
        }
        var driver = await db.Drivers.AsNoTracking().SingleOrDefaultAsync(d => d.AccountId == actor, ct);
        var current = driver is not null && t.CurrentDriverId == driver.Id && driver.EmploymentStatus == DriverEmploymentStatus.Active;
        var competing = driver is not null && await db.TripAssignments.AnyAsync(a => a.DriverId == driver.Id
            && a.IsCurrent && a.TripId != id && a.Trip.WorkCompletedAt == null
            && (a.Trip.ActualStartAt != null || (a.Trip.Status == TripStatus.Assigned
                && (a.Trip.ExecutionStartAt ?? a.Trip.PlannedStartAt) < (t.ExecutionStartAt ?? t.PlannedStartAt))), ct);
        ExecutionNextConnection? nextConnection = null;
        if (driver?.EmploymentStatus == DriverEmploymentStatus.Active || (await ActorAsync(actor,ct)).Role == AccountRole.Admin)
        {
            var nextAssignments = await db.TripAssignments.AsNoTracking().Where(a=>a.ConnectionSourceTripId==id && a.IsCurrent
                && (driver == null || a.DriverId == driver.Id) && a.Trip.CurrentDriverId == a.DriverId
                && a.Driver.EmploymentStatus == DriverEmploymentStatus.Active && a.Driver.Account.Status == AccountStatus.Active
                && !a.Driver.Account.MustChangePassword
                && a.Trip.Status == TripStatus.Assigned && a.StartedAt == null && a.EndedAt == null)
                .Select(a=>new {a.Id,a.TripId,a.Trip.TripCode,a.ConnectionMode,a.Trip.ExecutionStartAt}).ToArrayAsync(ct);
            var next = nextAssignments.Length == 1 ? nextAssignments[0] : null;
            if(next is not null) nextConnection=new(next.TripId,next.TripCode,next.ConnectionMode!,next.ExecutionStartAt,
                t.Status==TripStatus.Failed?"Chuyến đã kết thúc thất bại; cần kiểm tra căn cứ địa điểm và nối chuyến trước khi khởi hành nhiệm vụ tiếp theo.":
                next.ConnectionMode=="Direct" && t.WorkCompletedAt is null && t.CustomerCompletedAt is not null
                    ? "Công việc chưa kết thúc; cần hoàn tất bàn giao hàng còn giữ và để điều phối kiểm lại ảnh hưởng tới chuyến nối tiếp." : null,
                next.Id, await db.TripStops.AsNoTracking().Where(s => s.TripId == next.TripId && s.StopType == StopType.Pickup)
                    .OrderBy(s => s.PlannedSequence).Select(s => s.Address).FirstOrDefaultAsync(ct));
        }
        return new(id, t.TripCode, t.Request.Customer.CustomerName, t.Status.ToString(), t.RowVersion,
            t.ExecutionStartAt ?? t.PlannedStartAt, t.ExecutionCompletionAt ?? t.PlannedEndAt, t.ActualStartAt,
            t.CustomerCompletedAt, t.WorkCompletedAt, views, handover, CompanyHandoverOptions.Address,
            company.Value.Verified ? company.Value.Latitude : null, company.Value.Verified ? company.Value.Longitude : null,
            company.Value.Verified ? company.Value.VerificationSource : null,
            current && !competing && t.Status == TripStatus.Assigned, current && t.WorkCompletedAt == null&&t.Status!=TripStatus.Failed,
            await db.GpsLocations.Where(g => g.TripId == id).MaxAsync(g => (DateTimeOffset?)g.ReceivedAt, ct),
            await DepotReturnViewAsync(t, driver, ct), nextConnection,
            ComputeDeliveryOutcome(
                t.Status,
                lots.Select(l => (l.Id, l.Quantity, l.WeightKg)).ToArray(),
                stops.Select(s => (s.Id, s.StopType)).ToArray(),
                results.Select(r => (r.TripStopId, r.CargoLotId, r.ActualQuantity, r.ActualWeightKg)).ToArray()))
            { PerformedDriverName=await db.TripAssignments.AsNoTracking().Where(a=>a.TripId==id&&a.StartedAt!=null).OrderByDescending(a=>a.StartedAt).Select(a=>a.Driver.FullName).FirstOrDefaultAsync(ct),
                FailureIncidentId=t.Status==TripStatus.Failed?await db.Database.SqlQuery<long?>($"SELECT (to_jsonb(t)->>'failure_incident_id')::bigint AS \"Value\" FROM public.trips t WHERE trip_id={id}").SingleAsync(ct):null,
                CanHandover=t.Status==TripStatus.Failed&&driver?.EmploymentStatus==DriverEmploymentStatus.Active
                &&await FailurePerformerAsync(id,actor,ct)
                &&(h==null||h.Status==ReturnHandoverStatus.Pending) };
    }
    private void Audit(long actor, AccountRole role, long trip, string action, object? detail = null) => db.AuditLogs.Add(new()
    { ActorAccountId = actor, ActorType = role == AccountRole.Admin ? AuditActorType.Admin : AuditActorType.Driver,
        Action = "EXECUTION_" + action.Replace('-','_').ToUpperInvariant(), EntityType = "TRIP", EntityId = trip,
        Description = JsonSerializer.Serialize(new { TripId = trip, Action = action, Detail = detail }), CreatedAt = clock.GetUtcNow() });
    public async Task<ExecutionFile> UploadAsync(long actor,long tripId,long? stopId,string name,string mime,byte[] bytes,CancellationToken ct)
    {
        async Task<Account> Permission(Trip t)
        {
            var identity=await ActorAsync(actor,ct);
            if(identity.Role==AccountRole.Admin)
            {
                if(t.Status!=TripStatus.Failed||stopId!=null)throw new ForbiddenException("Admin chỉ tải ảnh bàn giao thay cho chuyến Giao thất bại.");
            }
            else
            {
                if(identity.Role!=AccountRole.Driver)throw new ForbiddenException("Không có quyền tải bằng chứng tác nghiệp.");
                if(t.Status==TripStatus.Failed&&stopId==null)
                {if(!await FailurePerformerAsync(tripId,actor,ct))throw new ForbiddenException("Không còn quyền bàn giao hàng của chuyến.");}
                else await AccessAsync(actor,tripId,true,ct);
            }
            if((t.Status!=TripStatus.InProgress&&t.Status!=TripStatus.Failed)||t.WorkCompletedAt!=null)
                throw new ConflictException("Công việc không còn nhận bằng chứng.");
            return identity;
        }
        await Permission(await AccessAsync(actor,tripId,false,ct));
        await files.ValidateAsync(name,mime,bytes,ct);
        var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await Logistics.Infrastructure.TransportRequests.RequestFulfillmentService.LockTripAsync(db,tripId,ct);
        await LockAsync(tripId,actor,ct);db.ChangeTracker.Clear();
        var identity=await Permission(await AccessAsync(actor,tripId,false,ct));
        var type=stopId is null?AttachmentEntityType.ReturnHandover:AttachmentEntityType.TripStop;
        long target;
        if(stopId is {} stop)
        {
            var visit=await db.TripStops.SingleOrDefaultAsync(s=>s.Id==stop&&s.TripId==tripId,ct);
            if(visit is null||Terminal(visit)||visit.ArrivedAt==null)throw new ConflictException("Điểm chưa đến hoặc đã xử lý.");
            target=stop;
        }
        else
        {
            var h=await db.ReturnHandovers.SingleOrDefaultAsync(h=>h.TripId==tripId&&h.CompanyAddress!=null,ct);
            if(h is null||h.Status!=ReturnHandoverStatus.Pending||h.ArrivedAt==null)throw new ConflictException("Chưa có bàn giao đang thực hiện hoặc đã bàn giao.");
            target=h.Id;
        }
        var existing=await db.Attachments.Where(a=>a.EntityType==type&&a.EntityId==target).ToArrayAsync(ct);
        var duplicate=existing.SingleOrDefault(a=>a.FileHash==hash);
        if(duplicate!=null){await tx.CommitAsync(ct);return FileDto(duplicate);}
        if(existing.Length>=10||existing.Sum(a=>a.FileSizeBytes)+bytes.Length>10_000_000)throw new BadRequestException("Mỗi bộ tối đa 10 ảnh, tổng 10.000.000 byte.");
        using var pending=await files.PutPendingAsync(bytes,ct);
        var attachment=new Attachment{EntityType=type,EntityId=target,FileName=name,ContentType=mime,
            StoragePath=pending.Key,FileSizeBytes=bytes.Length,FileHash=hash,UploadedByAccountId=actor,CreatedAt=clock.GetUtcNow()};
        db.Attachments.Add(attachment);Audit(actor,identity.Role,tripId,"evidence",new{EntityType=type.ToString(),EntityId=target,Hash=hash});
        await db.SaveChangesAsync(ct);ct.ThrowIfCancellationRequested();
        // A COMMIT acknowledgement can be lost. Preserve any possibly referenced file.
        pending.Retain();await tx.CommitAsync(ct);return FileDto(attachment);
    }
    public async Task<(byte[] Bytes, ExecutionFile File)> DownloadAsync(long actor, long trip, long file, CancellationToken ct)
    {
        await AccessAsync(actor, trip, false, ct);
        var a = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == file, ct)
            ?? throw new NotFoundException("Không tìm thấy ảnh.");
        var belongs = a.EntityType == AttachmentEntityType.TripStop
            ? await db.TripStops.AnyAsync(s => s.Id == a.EntityId && s.TripId == trip, ct)
            : a.EntityType == AttachmentEntityType.ReturnHandover && await db.ReturnHandovers.AnyAsync(h => h.Id == a.EntityId && h.TripId == trip, ct);
        if (!belongs) throw new NotFoundException("Không tìm thấy ảnh.");
        return (await files.ReadAsync(a.StoragePath, a.FileSizeBytes, a.FileHash, ct), FileDto(a));
    }
    private async Task LockAsync(long trip, long actor, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.trips WHERE trip_id={trip} FOR UPDATE", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT d.driver_id FROM public.drivers d JOIN public.trip_assignments a ON a.driver_id=d.driver_id WHERE a.trip_id={trip} ORDER BY d.driver_id FOR UPDATE OF d", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.accounts WHERE account_id={actor} FOR SHARE", ct);
    }
}
