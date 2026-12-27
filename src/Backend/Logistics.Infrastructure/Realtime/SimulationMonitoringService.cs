using System.Data;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Realtime;
using Logistics.Application.Trips;
using Logistics.Contracts.Realtime;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Realtime;

internal sealed class SimulationMonitoringService(LogisticsDbContext db, IOptionsMonitor<GpsSimulationOptions> flag,
    ITripExecutionService execution, TimeProvider clock) : ISimulationMonitoringService
{
    private async Task AdminAsync(long actor, bool requireEnabled, CancellationToken ct)
    {
        if (!await db.Accounts.AsNoTracking().AnyAsync(a => a.Id == actor && a.Role == AccountRole.Admin
            && a.Status == AccountStatus.Active && !a.MustChangePassword, ct)) throw new ForbiddenException("Chỉ Admin đang hoạt động được giám sát mô phỏng.");
        if (requireEnabled && !flag.CurrentValue.Enabled) throw new ForbiddenException("Giám sát mô phỏng đã tắt. Hãy quay về Tổng quan.");
    }
    public async Task<SimulationCapability> CapabilityAsync(long actor, CancellationToken ct)
    { await AdminAsync(actor, false, ct); return new(flag.CurrentValue.Enabled); }

    public async Task<SimulationSnapshot> SnapshotAsync(long actor, CancellationToken ct)
    {
        await AdminAsync(actor, true, ct);
        // One consistent batch of reads, no row locks and no provider calls per marker.
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            : null;
        if (tx is not null && db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        }
        var assignments = await db.TripAssignments.AsNoTracking().Include(a => a.Trip)
            .Include(a => a.Driver).ThenInclude(d => d.VehicleType)
            .Where(a => a.Driver.EmploymentStatus == DriverEmploymentStatus.Active && a.Driver.Account.Status == AccountStatus.Active
                && !a.Driver.Account.MustChangePassword &&
                ((a.IsCurrent && a.EndedAt == null && a.Trip.CurrentDriverId == a.DriverId && a.Trip.WorkCompletedAt == null)
                || (!a.IsCurrent && a.EndedAt == a.Trip.WorkCompletedAt && a.StartedAt == a.Trip.ActualStartAt
                    && a.Trip.DepotReturnDriverId == a.DriverId && a.Trip.DepotReturnStartedAt != null && a.Trip.DepotReturnedAt == null)))
            .ToArrayAsync(ct);
        var ids = assignments.Select(a => a.TripId).Distinct().ToArray();
        var validReturns = await db.Database.SqlQuery<long>($"SELECT trip_id AS \"Value\" FROM public.trips WHERE trip_id=ANY({ids}) AND depot_return_started_at IS NOT NULL AND depot_returned_at IS NULL AND public.is_current_depot_return_source(trip_id,depot_return_driver_id)").ToArrayAsync(ct);
        var stops = await db.TripStops.AsNoTracking().Where(s => ids.Contains(s.TripId)).ToArrayAsync(ct);
        var results = await db.StopCargoResults.AsNoTracking().Where(r => ids.Contains(r.TripStop.TripId))
            .Select(r => new { r.TripStop.TripId, r.CargoLotId, r.TripStop.StopType, r.ActualQuantity }).ToArrayAsync(ct);
        var handovers = await db.ReturnHandovers.AsNoTracking().Where(h => ids.Contains(h.TripId)).ToArrayAsync(ct);
        // Filter source BEFORE latest selection; a newer Real sample must not hide Simulated.
        var positions = await db.GpsLocations.AsNoTracking().Where(g => ids.Contains(g.TripId) && g.Source == GpsSource.Simulated)
            .GroupBy(g => new { g.TripId, g.DriverId }).Select(g => g.OrderByDescending(x => x.RecordedAt).ThenByDescending(x => x.Id).First()).ToArrayAsync(ct);
        var drivers = new List<SimulationDriver>();
        foreach (var group in assignments.GroupBy(a => a.DriverId))
        {
            var d = group.First().Driver;
            var actual = group.Where(a => a.Trip.ActualStartAt != null && a.Trip.WorkCompletedAt == null).ToArray();
            var returning = group.Where(a => a.Trip.DepotReturnStartedAt != null && a.Trip.DepotReturnedAt == null && a.Trip.WorkCompletedAt != null).ToArray();
            var pending = group.Where(a => a.IsCurrent && a.Trip.ActualStartAt == null).ToArray();
            var first = pending.Where(a => a.ConnectionSourceTripId == null || !pending.Any(p => p.TripId == a.ConnectionSourceTripId)).ToArray();
            var chosen = actual.Length == 1 && returning.Length == 0 ? actual[0]
                : returning.Length == 1 && actual.Length == 0 ? returning[0]
                : actual.Length == 0 && returning.Length == 0 && first.Length == 1 ? first[0] : null;
            if(chosen?.Trip.WorkCompletedAt!=null&&!validReturns.Contains(chosen.TripId))chosen=null;
            var context = chosen is null ? "Ambiguous" : chosen.Trip.WorkCompletedAt != null ? "DepotReturn" : chosen.Trip.ActualStartAt != null ? "Execution" : "Assigned";
            var state = "Unknown"; var description = "Cần đối chiếu phân công; chưa xác định duy nhất công việc hiện hành.";
            SimulationPosition? position = null;
            if (chosen is not null)
            {
                var t = chosen.Trip;
                var next = stops.Where(s => s.TripId == t.Id && s.Status is not (TripStopStatus.Completed or TripStopStatus.Partial or TripStopStatus.Failed))
                    .OrderBy(s => s.StopType == StopType.Pickup ? 0 : 1).ThenBy(s => s.PlannedSequence).FirstOrDefault();
                var held = results.Where(r => r.TripId == t.Id).GroupBy(r => r.CargoLotId)
                    .Any(g => g.Sum(r => r.StopType == StopType.Pickup ? r.ActualQuantity ?? 0 : -(r.ActualQuantity ?? 0)) > 0);
                var handover = handovers.SingleOrDefault(h => h.TripId == t.Id);
                if (context == "DepotReturn") { state = "Moving"; description = "Đang về Kho — chưa xác nhận đã về"; }
                else if (context == "Assigned") { state = "Assigned"; description = "Chờ khởi hành"; }
                else if (next?.ArrivedAt != null) { state = "Processing"; description = (next.ServiceStartedAt != null ? "Đang xử lý: " : "Đã đến: ") + next.Address; }
                else if (next != null) { state = t.Status == TripStatus.Paused ? "Paused" : "Moving"; description = (state == "Paused" ? "Tạm dừng trước điểm: " : "Đang tới điểm: ") + next.Address; }
                else if (held && handover?.HandedOverAt == null) { state = "Handover"; description = handover?.ArrivedAt != null ? "Đang bàn giao công ty" : "Cần bàn giao Kho"; }
                else { state = "Finishing"; description = "Chờ xác nhận kết thúc công việc"; }
                // No historical position is carried into an unstarted successor.
                var p = positions.SingleOrDefault(p => p.TripId == t.Id && p.DriverId == d.Id);
                var start = context == "DepotReturn" ? t.DepotReturnStartedAt : t.ActualStartAt;
                if (p != null && start != null && p.RecordedAt >= start)
                    position = new(p.Id, p.TripId, p.DriverId, p.Latitude, p.Longitude, p.AccuracyMeters, p.RecordedAt, p.ReceivedAt);
            }
            drivers.Add(new(d.Id, d.DriverCode, d.FullName, d.VehicleType?.Name, chosen?.TripId, chosen?.Trip.TripCode,
                context, state, description, position, group.Where(a => a.IsCurrent).Select(a => a.TripId).Distinct().ToArray(),
                context=="DepotReturn"?chosen?.Trip.DepotReturnStartedAt:chosen?.Trip.ActualStartAt));
        }
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
        await AdminAsync(actor, true, ct);
        return new(clock.GetUtcNow(), drivers.OrderBy(d => d.DriverCode, StringComparer.Ordinal).ToArray());
    }
    public async Task<SimulationDetail> DetailAsync(long actor, long driver, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(actor, ct);
        var row = snapshot.Drivers.SingleOrDefault(d => d.DriverId == driver) ?? throw new NotFoundException("Tài xế không còn trong phạm vi giám sát.");
        if (row.TripId is not { } trip) return new(row, "", null, null, row.Description);
        var progress = await execution.ReadAsync(actor, trip, ct);
        if(progress.NextConnection is {} next&&!row.AssignedTripIds.Contains(next.TripId))progress=progress with {NextConnection=null};
        var account = await db.Drivers.AsNoTracking().Where(d => d.Id == driver).Select(d => d.AccountId).SingleAsync(ct);
        Logistics.Contracts.Trips.GpsJourneySegment? segment = null; string? issue = null;
        try { var journey = await execution.ReadGpsJourneyAsync(account, trip, ct); segment = journey.Segment; issue = journey.BlockedReason; }
        catch (Exception e) when (e is ConflictException or ForbiddenException or NotFoundException) { issue = "Căn cứ hành trình đã thay đổi. Hãy làm mới chi tiết."; }
        await AdminAsync(actor, true, ct);
        var current = (await SnapshotAsync(actor, ct)).Drivers.SingleOrDefault(d => d.DriverId == driver);
        if (current?.TripId != trip || current.Context != row.Context) throw new ConflictException("Công việc hiện hành đã thay đổi. Hãy làm mới.");
        var request = await db.Trips.AsNoTracking().Where(t => t.Id == trip).Select(t => t.Request.RequestCode).SingleAsync(ct);
        return new(current, request, progress, segment, issue);
    }
    public async Task<(byte[] Bytes, Logistics.Contracts.Trips.ExecutionFile File)> EvidenceAsync(long actor, long driver, long trip, long file, CancellationToken ct)
    {
        var row = (await SnapshotAsync(actor, ct)).Drivers.SingleOrDefault(d => d.DriverId == driver);
        if (row?.TripId != trip) throw new NotFoundException("Bằng chứng không thuộc công việc đang giám sát.");
        var evidence = await execution.DownloadAsync(actor, trip, file, ct);
        await AdminAsync(actor, true, ct); return evidence;
    }
}
