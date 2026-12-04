using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripExecutionService(LogisticsDbContext db, TimeProvider clock,
    IOptions<CompanyHandoverOptions> company, ExecutionFileStore files,
    Logistics.Application.Geospatial.IRoutingService? routing = null,
    IOptionsMonitor<GpsSimulationOptions>? simulation = null,
    Microsoft.Extensions.Caching.Memory.IMemoryCache? routeCache = null) : ITripExecutionService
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
        if (account.Role == AccountRole.Driver)
        {
            if (!await db.TripAssignments.AnyAsync(a => a.TripId == id && a.Driver.AccountId == actor
                && ((a.IsCurrent && trip.CurrentDriverId == a.DriverId) || (trip.WorkCompletedAt != null && a.EndedAt == trip.WorkCompletedAt)), ct))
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
    public async Task<IReadOnlyList<ExecutionProgress>> ListAsync(long actor, CancellationToken ct)
    {
        var account = await ActorAsync(actor, ct);
        var query = db.Trips.AsNoTracking();
        if (account.Role == AccountRole.Driver)
            query = query.Where(t => db.TripAssignments.Any(a => a.TripId == t.Id && a.Driver.AccountId == actor
                && ((a.IsCurrent && t.CurrentDriverId == a.DriverId) || (t.WorkCompletedAt != null && a.EndedAt == t.WorkCompletedAt))));
        else if (account.Role == AccountRole.Staff) query = query.Where(t => t.Request.CreatedByAccountId == actor);
        else if (account.Role != AccountRole.Admin) throw new ForbiddenException("Không có quyền.");
        var ids = await query.OrderByDescending(t => t.Id).Take(100).Select(t => t.Id).ToListAsync(ct);
        var result = new List<ExecutionProgress>();
        foreach (var id in ids) result.Add(await ReadAsync(actor, id, ct));
        return result;
    }
    internal static bool Terminal(TripStop s) => s.Status is TripStopStatus.Completed or TripStopStatus.Partial or TripStopStatus.Failed;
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
            current && !competing && t.Status == TripStatus.Assigned, current && t.WorkCompletedAt == null,
            await db.GpsLocations.Where(g => g.TripId == id).MaxAsync(g => (DateTimeOffset?)g.ReceivedAt, ct),
            await DepotReturnViewAsync(t, driver, ct), nextConnection,
            lots.Count==0||lots.Any(l=>!results.Any(r=>r.CargoLotId==l.Id&&r.ActualQuantity!=null&&r.ActualWeightKg!=null&&stops.Any(s=>s.Id==r.TripStopId&&s.StopType==StopType.Delivery)))?"Unknown":
            lots.All(l=>Actual(l,StopType.Delivery,false)==l.Quantity&&Actual(l,StopType.Delivery,true)==l.WeightKg)?"Full":lots.Any(l=>Actual(l,StopType.Delivery,false)>0||Actual(l,StopType.Delivery,true)>0)?"Partial":"None");
    }
    private void Audit(long actor, AccountRole role, long trip, string action, object? detail = null) => db.AuditLogs.Add(new()
    { ActorAccountId = actor, ActorType = role == AccountRole.Admin ? AuditActorType.Admin : AuditActorType.Driver,
        Action = "EXECUTION_" + action.Replace('-','_').ToUpperInvariant(), EntityType = "TRIP", EntityId = trip,
        Description = JsonSerializer.Serialize(new { TripId = trip, Action = action, Detail = detail }), CreatedAt = clock.GetUtcNow() });
    public async Task<ExecutionFile> UploadAsync(long actor, long tripId, long? stopId, string name, string mime, byte[] bytes, CancellationToken ct)
    {
        var before = await AccessAsync(actor, tripId, true, ct);
        if ((await ActorAsync(actor, ct)).Role != AccountRole.Driver) throw new ForbiddenException("Chỉ tài xế tải bằng chứng tác nghiệp.");
        if (before.Status != TripStatus.InProgress || before.WorkCompletedAt != null) throw new ConflictException("Công việc không còn nhận bằng chứng.");
        var beforeType = stopId is null ? AttachmentEntityType.ReturnHandover : AttachmentEntityType.TripStop;
        long beforeTarget;
        if (stopId is { } requestedStop)
        {
            var requested = await db.TripStops.AsNoTracking().SingleOrDefaultAsync(s => s.Id == requestedStop && s.TripId == tripId, ct);
            if (requested is null || Terminal(requested) || requested.ArrivedAt is null) throw new ConflictException("Điểm chưa đến hoặc đã xử lý.");
            beforeTarget = requestedStop;
        }
        else
        {
            var requested = await db.ReturnHandovers.AsNoTracking().SingleOrDefaultAsync(h => h.TripId == tripId && h.CompanyAddress != null && h.ArrivedAt != null && h.Status == ReturnHandoverStatus.Pending, ct)
                ?? throw new ConflictException("Chưa có bàn giao công ty đang thực hiện.");
            beforeTarget = requested.Id;
        }
        await files.ValidateAsync(name, mime, bytes, ct);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var beforeFiles = await db.Attachments.AsNoTracking().Where(a => a.EntityType == beforeType && a.EntityId == beforeTarget).ToListAsync(ct);
        var beforeDuplicate = beforeFiles.SingleOrDefault(a => a.FileHash == hash);
        if (beforeDuplicate is not null) return FileDto(beforeDuplicate);
        if (beforeFiles.Count >= 10 || beforeFiles.Sum(a => a.FileSizeBytes) + bytes.Length > 10_000_000)
            throw new BadRequestException("Mỗi bộ tối đa 10 ảnh, tổng 10.000.000 byte.");
        // IO is deliberately outside transaction; an unreferenced private file is retained if DB outcome is uncertain.
        var key = await files.PutAsync(bytes, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(tripId, actor, ct);
        var trip = await AccessAsync(actor, tripId, true, ct);
        if (trip.Status != TripStatus.InProgress || trip.WorkCompletedAt != null) throw new ConflictException("Công việc không còn nhận bằng chứng.");
        var type = stopId is null ? AttachmentEntityType.ReturnHandover : AttachmentEntityType.TripStop;
        long target;
        if (stopId is { } stop)
        {
            var s = await db.TripStops.SingleOrDefaultAsync(s => s.Id == stop && s.TripId == tripId, ct);
            if (s is null || Terminal(s) || s.ArrivedAt == null) throw new ConflictException("Điểm chưa đến hoặc đã xử lý.");
            target = stop;
        }
        else
        {
            var h = await db.ReturnHandovers.SingleOrDefaultAsync(h => h.TripId == tripId && h.CompanyAddress != null, ct);
            if (h is null || h.Status != ReturnHandoverStatus.Pending || h.ArrivedAt == null) throw new ConflictException("Chưa đến nơi bàn giao hoặc đã bàn giao.");
            target = h.Id;
        }
        var existing = await db.Attachments.Where(a => a.EntityType == type && a.EntityId == target).ToListAsync(ct);
        var duplicate = existing.SingleOrDefault(a => a.FileHash == hash);
        if (duplicate is not null) { await tx.CommitAsync(ct); return FileDto(duplicate); }
        if (existing.Count >= 10 || existing.Sum(a => a.FileSizeBytes) + bytes.Length > 10_000_000)
            throw new BadRequestException("Mỗi bộ tối đa 10 ảnh, tổng 10.000.000 byte.");
        var attachment = new Attachment { EntityType = type, EntityId = target, FileName = name,
            ContentType = mime, StoragePath = key, FileSizeBytes = bytes.Length, FileHash = hash,
            UploadedByAccountId = actor, CreatedAt = clock.GetUtcNow() };
        db.Attachments.Add(attachment); Audit(actor, AccountRole.Driver, tripId, "evidence", new { EntityType = type.ToString(), EntityId = target, Hash = hash });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return FileDto(attachment);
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
