using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripExecutionService
{
    private sealed record EmptyFailedTripRow(long TripId, bool IsEmpty);
    private sealed record FailedHistoryEndRow(long TripId, DateTimeOffset? EndedAt);

    private sealed record DepotReturnBatchContext(
        IReadOnlySet<long> FailurePerformerTripIds,
        IReadOnlySet<long> EmptyFailedTripIds,
        IReadOnlyDictionary<(long TripId, long DriverId), FailedTripLocation.Evidence> FailedEndpoints,
        IReadOnlySet<long> DriverAssignedTripIds,
        IReadOnlyDictionary<long, Trip> AllDriverTripsById,
        IReadOnlyDictionary<long, TripAssignment[]> AssignmentsByTripId,
        IReadOnlyDictionary<long, TripStop[]> StopsByTripId,
        IReadOnlyDictionary<long, long[]> RequestStopIdsByRequestId,
        IReadOnlySet<long> ResultTripIds,
        IReadOnlyDictionary<long, DateTimeOffset?> FailedHistoricalEndByTripId,
        IReadOnlySet<long> DriverActiveDepotReturnTripIds);

    private async Task<DepotReturnBatchContext?> LoadDepotReturnBatchAsync(
        IReadOnlyList<Trip> visibleTrips,
        Driver? driver,
        IReadOnlySet<long> failurePerformerTripIds,
        CancellationToken ct)
    {
        if (driver is null || driver.EmploymentStatus != DriverEmploymentStatus.Active)
        {
            return null;
        }

        var failedTripIds = visibleTrips
            .Where(t => t.Status == TripStatus.Failed)
            .Select(t => t.Id)
            .Distinct()
            .ToArray();

        var emptyFailedTripIds = new HashSet<long>();
        IReadOnlyDictionary<(long TripId, long DriverId), FailedTripLocation.Evidence> failedEndpoints =
            new Dictionary<(long TripId, long DriverId), FailedTripLocation.Evidence>();

        if (failedTripIds.Length > 0)
        {
            if (db.Database.IsNpgsql())
            {
                var emptyRows = await db.Database.SqlQuery<EmptyFailedTripRow>($"""
                    SELECT id AS "TripId", public.log39_empty_failed_trip(id, {driver.Id}) AS "IsEmpty"
                    FROM unnest({failedTripIds}) AS id
                    """).ToArrayAsync(ct);
                emptyFailedTripIds = emptyRows
                    .Where(r => r.IsEmpty)
                    .Select(r => r.TripId)
                    .ToHashSet();
            }

            failedEndpoints = await FailedTripLocation.ReadManyAsync(
                db,
                failedTripIds.Select(tid => (tid, driver.Id)).ToArray(),
                ct);
        }

        var completedVisibleIds = visibleTrips
            .Where(t => t.Status != TripStatus.Failed && t.WorkCompletedAt != null)
            .Select(t => t.Id)
            .ToArray();

        var driverAssignedTripIds = new HashSet<long>();
        var allDriverTripsById = new Dictionary<long, Trip>();
        var assignmentsByTripId = new Dictionary<long, TripAssignment[]>();
        var stopsByTripId = new Dictionary<long, TripStop[]>();
        var requestStopIdsByRequestId = new Dictionary<long, long[]>();
        var resultTripIds = new HashSet<long>();
        var failedHistoricalEndByTripId = new Dictionary<long, DateTimeOffset?>();
        var driverActiveDepotReturnTripIds = new HashSet<long>();

        if (completedVisibleIds.Length > 0)
        {
            var assignedIds = await db.TripAssignments.AsNoTracking()
                .Where(a => a.DriverId == driver.Id)
                .Select(a => a.TripId)
                .Distinct()
                .ToArrayAsync(ct);
            driverAssignedTripIds = assignedIds.ToHashSet();

            var relevantTripIds = assignedIds.Union(completedVisibleIds).Distinct().ToArray();
            if (relevantTripIds.Length > 0)
            {
                allDriverTripsById = await db.Trips.AsNoTracking()
                    .Where(t => relevantTripIds.Contains(t.Id))
                    .ToDictionaryAsync(t => t.Id, ct);

                assignmentsByTripId = (await db.TripAssignments.AsNoTracking()
                    .Where(a => relevantTripIds.Contains(a.TripId))
                    .ToArrayAsync(ct))
                    .GroupBy(a => a.TripId)
                    .ToDictionary(g => g.Key, g => g.ToArray());

                stopsByTripId = (await db.TripStops.AsNoTracking()
                    .Where(s => relevantTripIds.Contains(s.TripId))
                    .ToArrayAsync(ct))
                    .GroupBy(s => s.TripId)
                    .ToDictionary(g => g.Key, g => g.ToArray());

                var relevantRequestIds = allDriverTripsById.Values
                    .Select(t => t.RequestId)
                    .Distinct()
                    .ToArray();
                if (relevantRequestIds.Length > 0)
                {
                    requestStopIdsByRequestId = (await db.RequestStops.AsNoTracking()
                        .Where(s => relevantRequestIds.Contains(s.RequestId))
                        .Select(s => new { s.RequestId, s.Id })
                        .ToArrayAsync(ct))
                        .GroupBy(s => s.RequestId)
                        .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToArray());
                }

                resultTripIds = (await db.StopCargoResults.AsNoTracking()
                    .Where(r => relevantTripIds.Contains(r.TripStop.TripId)
                        && (r.ActualQuantity != null || r.ActualWeightKg != null || r.ResultStatus != StopCargoResultStatus.Pending))
                    .Select(r => r.TripStop.TripId)
                    .Distinct()
                    .ToArrayAsync(ct))
                    .ToHashSet();

                driverActiveDepotReturnTripIds = allDriverTripsById.Values
                    .Where(t => t.DepotReturnDriverId == driver.Id
                        && t.DepotReturnStartedAt != null
                        && t.DepotReturnedAt == null)
                    .Select(t => t.Id)
                    .ToHashSet();

                var histFailedIds = allDriverTripsById.Values
                    .Where(t => t.Status == TripStatus.Failed && driverAssignedTripIds.Contains(t.Id))
                    .Select(t => t.Id)
                    .ToArray();
                if (histFailedIds.Length > 0 && db.Database.IsNpgsql())
                {
                    var histRows = await db.Database.SqlQuery<FailedHistoryEndRow>($"""
                        SELECT id AS "TripId", public.log39_failed_history_end(id, {driver.Id}) AS "EndedAt"
                        FROM unnest({histFailedIds}) AS id
                        """).ToArrayAsync(ct);
                    failedHistoricalEndByTripId = histRows.ToDictionary(r => r.TripId, r => r.EndedAt);
                }
            }
        }

        return new DepotReturnBatchContext(
            failurePerformerTripIds,
            emptyFailedTripIds,
            failedEndpoints,
            driverAssignedTripIds,
            allDriverTripsById,
            assignmentsByTripId,
            stopsByTripId,
            requestStopIdsByRequestId,
            resultTripIds,
            failedHistoricalEndByTripId,
            driverActiveDepotReturnTripIds);
    }

    private async Task<string?> ReturnBlockAsync(Trip trip, Driver? driver, CancellationToken ct, DepotReturnBatchContext? batch = null)
    {
        if (driver is null || driver.EmploymentStatus != DriverEmploymentStatus.Active) return "Không có quyền xác nhận hành trình này.";
        if(trip.Status==TripStatus.Failed)
        {
            var isPerformer = batch is not null
                ? batch.FailurePerformerTripIds.Contains(trip.Id)
                : await FailurePerformerAsync(trip.Id, driver.AccountId, ct);
            if (!isPerformer) return "Chỉ tài xế thực hiện chuyến lúc thất bại được xác nhận đã về Kho.";
            if(!company.Value.Verified)return "Cần địa điểm Kho đã xác minh; liên hệ điều phối để cấu hình Kho.";
            var isEmpty = batch is not null
                ? batch.EmptyFailedTripIds.Contains(trip.Id)
                : await db.Database.SqlQuery<bool>($"SELECT public.log39_empty_failed_trip({trip.Id},{driver.Id}) AS \"Value\"").SingleAsync(ct);
            if (!isEmpty)
                return "Chỉ xác nhận đã về Kho khi không còn hàng trên xe và chưa thực hiện chuyến khác. Nếu còn hàng, thực hiện bàn giao hàng sau sự cố.";
            return null;
        }
        var assignments = batch is not null
            ? (batch.AssignmentsByTripId.TryGetValue(trip.Id, out var loadedAssignments) ? loadedAssignments : [])
            : await db.TripAssignments.AsNoTracking().Where(a => a.TripId == trip.Id).ToArrayAsync(ct);
        var stops = batch is not null
            ? (batch.StopsByTripId.TryGetValue(trip.Id, out var loadedStops) ? loadedStops : [])
            : await db.TripStops.AsNoTracking().Where(s => s.TripId == trip.Id).ToArrayAsync(ct);
        var expected = batch is not null
            ? (batch.RequestStopIdsByRequestId.TryGetValue(trip.RequestId, out var loadedExpected) ? loadedExpected : [])
            : await db.RequestStops.AsNoTracking().Where(s => s.RequestId == trip.RequestId).Select(s => s.Id).ToArrayAsync(ct);
        if (trip.WorkCompletedAt is null || ActualCompletionEvidence.Resolve(trip, driver.Id, assignments, stops, expected, clock.GetUtcNow()) is null)
            return "Cần hoàn tất công việc và có đủ căn cứ thực tế trước khi về Kho.";
        if (trip.WorkEndSource?.StartsWith("Company:", StringComparison.Ordinal) == true)
            return "Nhiệm vụ đã kết thúc tại Kho sau bàn giao hàng.";
        if (trip.DepotReturnStartedAt is null && !company.Value.Verified) return "Chưa có địa điểm Kho đã xác minh để tính hành trình.";
        if (trip.DepotReturnDriverId is { } owner && owner != driver.Id) return "Không có quyền xác nhận hành trình này.";
        // A saved return keeps its origin and route, but newer actual work can
        // invalidate permission to use or confirm that origin.
        if (trip.DepotReturnedAt is null && await ReturnOriginBlockAsync(trip, driver.Id, ct, batch) is { } originBlock)
            return originBlock;
        var hasDirectOrActive = batch is not null
            ? batch.AllDriverTripsById.Values.Any(otherTrip =>
                otherTrip.Id != trip.Id
                && batch.AssignmentsByTripId.TryGetValue(otherTrip.Id, out var otherAssignments)
                && otherAssignments.Any(a =>
                    a.DriverId == driver.Id
                    && a.IsCurrent
                    && (otherTrip.ActualStartAt != null
                        || (a.ConnectionSourceTripId == trip.Id && a.ConnectionMode == "Direct"))))
            : await db.TripAssignments.AnyAsync(a => a.DriverId == driver.Id && a.TripId != trip.Id && a.IsCurrent
                && (a.Trip.ActualStartAt != null || (a.ConnectionSourceTripId == trip.Id && a.ConnectionMode == "Direct")), ct);
        if (hasDirectOrActive)
            return "Đã có nhiệm vụ nối thẳng hoặc công việc khác đang thực hiện. Cần điều phối kiểm tra lại chuỗi.";
        var hasActiveReturn = batch is not null
            ? batch.DriverActiveDepotReturnTripIds.Any(tid => tid != trip.Id)
            : await db.Trips.AnyAsync(t => t.Id != trip.Id && t.DepotReturnDriverId == driver.Id
                && t.DepotReturnStartedAt != null && t.DepotReturnedAt == null, ct);
        if (hasActiveReturn) return "Đang có hành trình về Kho khác chưa xác nhận.";
        return null;
    }

    private async Task<string?> ReturnOriginBlockAsync(Trip source, long driver, CancellationToken ct, DepotReturnBatchContext? batch = null)
    {
        const string ambiguous = "Không xác định được duy nhất nguồn bắt đầu về Kho do căn cứ thực hiện thiếu hoặc mâu thuẫn. Hãy tải lại công việc hiện hành và liên hệ điều phối.";
        const string stale = "Chuyến cũ này không còn là nguồn bắt đầu về Kho vì tài xế đã thực hiện công việc khác hoặc các mốc thực tế chồng lấn. Hãy tải lại công việc hiện hành và liên hệ điều phối.";
        var ids = batch is not null
            ? batch.DriverAssignedTripIds.Where(tid => tid != source.Id).ToArray()
            : await db.TripAssignments.AsNoTracking().Where(a => a.DriverId == driver && a.TripId != source.Id)
                .Select(a => a.TripId).Distinct().ToArrayAsync(ct);
        if (ids.Length == 0) return null;
        var trips = batch is not null
            ? ids.Where(batch.AllDriverTripsById.ContainsKey).Select(tid => batch.AllDriverTripsById[tid]).ToArray()
            : await db.Trips.AsNoTracking().Where(t => ids.Contains(t.Id)).ToArrayAsync(ct);
        var assignments = batch is null
            ? await db.TripAssignments.AsNoTracking().Where(a => ids.Contains(a.TripId)).ToArrayAsync(ct)
            : null;
        var stops = batch is null
            ? await db.TripStops.AsNoTracking().Where(s => ids.Contains(s.TripId)).ToArrayAsync(ct)
            : null;
        var requestIds = batch is null ? trips.Select(t => t.RequestId).ToArray() : null;
        var expected = batch is null
            ? await db.RequestStops.AsNoTracking().Where(s => requestIds!.Contains(s.RequestId)).ToArrayAsync(ct)
            : null;
        var resultTrips = batch is null
            ? await db.StopCargoResults.AsNoTracking().Where(r => ids.Contains(r.TripStop.TripId)
                && (r.ActualQuantity != null || r.ActualWeightKg != null || r.ResultStatus != StopCargoResultStatus.Pending))
                .Select(r => r.TripStop.TripId).Distinct().ToArrayAsync(ct)
            : null;
        foreach (var other in trips)
        {
            var history = batch is not null
                ? (batch.AssignmentsByTripId.TryGetValue(other.Id, out var loadedHistory) ? loadedHistory : [])
                : assignments!.Where(a => a.TripId == other.Id).ToArray();
            var visits = batch is not null
                ? (batch.StopsByTripId.TryGetValue(other.Id, out var loadedVisits) ? loadedVisits : [])
                : stops!.Where(s => s.TripId == other.Id).ToArray();
            var hasResult = batch is not null
                ? batch.ResultTripIds.Contains(other.Id)
                : resultTrips!.Contains(other.Id);
            var actual = history.Any(a => a.DriverId == driver && a.StartedAt != null)
                || other.ActualStartAt != null || other.WorkCompletedAt != null || other.CompletedAt != null || other.CustomerCompletedAt != null
                || visits.Any(s => s.Status != TripStopStatus.Pending || s.ArrivedAt != null || s.ServiceStartedAt != null
                    || s.CompletedAt != null || s.ActualSequence != null) || hasResult;
            if (!actual) continue; // An unstarted future assignment is not actual work.
            if (other.ActualStartAt >= source.WorkCompletedAt && history.Any(a => a.DriverId == driver
                && a.StartedAt >= a.AssignedAt && a.StartedAt == other.ActualStartAt)) return stale;
            var expectedStopIds = batch is not null
                ? (batch.RequestStopIdsByRequestId.TryGetValue(other.RequestId, out var loadedStopIds) ? loadedStopIds : [])
                : expected!.Where(s => s.RequestId == other.RequestId).Select(s => s.Id).ToArray();
            var ended = other.Status == TripStatus.Failed
                ? (batch is not null
                    ? (batch.FailedHistoricalEndByTripId.TryGetValue(other.Id, out var cachedEnd) ? cachedEnd : null)
                    : await FailedTripLocation.ReadHistoricalEndAsync(db, other.Id, driver, ct))
                : ActualCompletionEvidence.Resolve(other, driver, history, visits,
                    expectedStopIds, clock.GetUtcNow())?.CompletedAt;
            if (other.ActualStartAt is null || source.ActualStartAt is null || ended is null) return ambiguous;
            // Every other actual job must be a proven, non-overlapping predecessor.
            // IDs, creation order and planned times cannot establish the current origin.
            if (other.ActualStartAt >= source.ActualStartAt || ended > source.ActualStartAt)
                return stale;
        }
        return null;
    }

    private async Task<ExecutionDepotReturn> DepotReturnViewAsync(Trip trip, Driver? driver, CancellationToken ct, DepotReturnBatchContext? batch = null)
    {
        var reason = await ReturnBlockAsync(trip, driver, ct, batch);
        if(trip.Status==TripStatus.Failed)
        {
            var actual = driver is null
                ? null
                : (batch is not null
                    ? (batch.FailedEndpoints.TryGetValue((trip.Id, driver.Id), out var cachedActual) ? cachedActual : null)
                    : await FailedTripLocation.ReadAsync(db, trip.Id, driver.Id, ct));
            return new(CompanyHandoverOptions.Address,null,null,actual?.At,false,reason is null&&actual is null,
                actual is not null?null:reason??"Sau khi xử lý sự cố, chỉ bấm Đã về Kho khi thực tế đã tới Kho. Đây là xác nhận vị trí, không phải bàn giao hàng hoặc hoàn thành chuyến.",
                actual?.Latitude,actual?.Longitude);
        }
        return new(CompanyHandoverOptions.Address, trip.DepotReturnStartedAt, trip.DepotReturnEstimatedAt, trip.DepotReturnedAt,
            reason is null && trip.DepotReturnStartedAt is null,
            reason is null && trip.DepotReturnStartedAt is not null && trip.DepotReturnedAt is null, reason,
            trip.DepotLatitude, trip.DepotLongitude);
    }

    private async Task<string> ReturnSourceBasisAsync(long driver, long id, CancellationToken ct)
    {
        var work = await DepotReturnHistory.ReadBasisAsync(db, driver, ct);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { id, work,
            company.Value.Latitude, company.Value.Longitude, company.Value.VerificationSource })));
    }

    private async Task<ExecutionProgress> DepotReturnCommandAsync(long actor, long id, string action, object input, CancellationToken ct)
    {
        var account = await ActorAsync(actor, ct);
        if (account.Role != AccountRole.Driver) throw new ForbiddenException("Chỉ tài xế sở hữu hành trình được xác nhận.");
        if (input is not ExecutionCommand command || command.CommandId == Guid.Empty || command.RowVersion < 0)
            throw new BadRequestException("Cần mã thao tác và phiên bản hiện hành.");
        var before = await AccessAsync(actor, id, false, ct);
        if(before.Status==TripStatus.Failed&&action!="depot-return-confirm")
            throw new ConflictException("Chuyến thất bại không có điểm xuất phát được xác nhận để tính hành trình về. Khi thực tế đã tới Kho và không còn hàng, chọn Đã về Kho.");
        var driver = await db.Drivers.AsNoTracking().SingleAsync(d => d.AccountId == actor, ct);
        var path = $"/api/trip-execution/{id}/{action}/";
        var key = command.CommandId.ToString("N");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command)));
        async Task<bool> Replay()
        {
            var old = await db.IdempotencyRequests.AsNoTracking().SingleOrDefaultAsync(i => i.AccountId == actor
                && i.HttpMethod == IdempotencyHttpMethod.Post && i.RequestPath == path && i.IdempotencyKey == key, ct);
            if (old is null) return false;
            if (old.RequestHash != hash || old.ProcessingStatus != IdempotencyProcessingStatus.Completed)
                throw new ConflictException("Mã thao tác đã dùng với nội dung khác hoặc chưa rõ kết quả.");
            return true;
        }
        if (await Replay()) return await ReadAsync(actor, id, ct);
        var blocked = await ReturnBlockAsync(before, driver, ct);
        if (blocked is not null) throw new ConflictException(blocked);
        if (before.RowVersion != command.RowVersion) throw new ConflictException("Tiến trình đã thay đổi. Tải lại trước khi tiếp tục.");
        var basis = await ReturnSourceBasisAsync(driver.Id, id, ct);
        double? seconds = null;
        if (action == "depot-return-start")
        {
            if (before.DepotReturnStartedAt is not null) throw new ConflictException("Hành trình về Kho đã bắt đầu.");
            if (routing is null || before.WorkEndLatitude is null || before.WorkEndLongitude is null)
                throw new ConflictException("Chưa đủ căn cứ tính tuyến về Kho.");
            // Provider runs before opening the write transaction.
            try
            {
                var route = await routing.CalculateAsync([
                    new GeoCoordinate((double)before.WorkEndLatitude, (double)before.WorkEndLongitude),
                    new GeoCoordinate((double)company.Value.Latitude!.Value, (double)company.Value.Longitude!.Value)], ct);
                if (!TripPlanningService.ValidRoute(route, 2)) throw new GeoProviderException(GeoFailure.InvalidResponse);
                seconds = route.Legs![0].DurationSeconds;
            }
            catch (GeoProviderException) { throw new ConflictException("Chưa tính được tuyến về Kho. Hãy tải lại và thử sau."); }
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Logistics.Infrastructure.TransportRequests.RequestFulfillmentService.LockTripAsync(db,id,ct);
        await LockAsync(id, actor, ct);
        db.ChangeTracker.Clear();
        if (await Replay()) { await tx.CommitAsync(ct); return await ReadAsync(actor, id, ct); }
        var trip = await AccessAsync(actor, id, false, ct);
        driver = await db.Drivers.AsNoTracking().SingleAsync(d => d.AccountId == actor, ct);
        blocked = await ReturnBlockAsync(trip, driver, ct);
        if (blocked is not null) throw new ConflictException(blocked);
        if (trip.RowVersion != command.RowVersion || basis != await ReturnSourceBasisAsync(driver.Id, id, ct))
            throw new ConflictException("Căn cứ hành trình đã thay đổi. Tải lại trước khi tiếp tục.");
        var utcTicks = clock.GetUtcNow().UtcTicks;
        var now = new DateTimeOffset(utcTicks - utcTicks % 10, TimeSpan.Zero);
        if(trip.Status==TripStatus.Failed)
        {
            if(await FailedTripLocation.ReadAsync(db,id,driver.Id,ct) is not null)
                throw new ConflictException("Đã có bằng chứng vị trí; tải lại để đối chiếu, không ghi lại.");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.failed_trip_depot_arrivals(trip_id,driver_id,confirmed_at,latitude,longitude,address,location_source) VALUES ({id},{driver.Id},{now},{company.Value.Latitude!.Value},{company.Value.Longitude!.Value},{CompanyHandoverOptions.Address},{company.Value.VerificationSource!})",ct);
            // Touch the existing versioned aggregate; failure/work milestones stay immutable.
            trip.UpdatedAt=now;
            db.Entry(trip).Property(t=>t.UpdatedAt).IsModified=true;
        }
        else if (action == "depot-return-start")
        {
            if (trip.DepotReturnStartedAt is not null || now < trip.WorkCompletedAt) throw new ConflictException("Mốc về Kho không còn hợp lệ.");
            var duration = seconds!.Value;
            if (duration >= (DateTimeOffset.MaxValue - now).TotalSeconds)
                throw new ConflictException("Thời lượng tuyến về Kho vượt giới hạn thời gian có thể lưu. Cần tính lại tuyến.");
            // Npgsql truncates timestamp ticks to microseconds, while make_interval rounds
            // fractional seconds. Compute with the constraint's exact expression and double
            // parameter so the persisted duration and ETA agree after the Npgsql round-trip.
            var estimated = await db.Database.SqlQuery<DateTime>(
                $"SELECT {now}::timestamptz + make_interval(secs => {duration}::double precision) AS \"Value\"")
                .SingleAsync(ct);
            trip.DepotReturnDriverId = driver.Id; trip.DepotReturnStartedAt = now;
            trip.DepotReturnRouteSeconds = duration; trip.DepotReturnEstimatedAt = new DateTimeOffset(estimated);
            trip.DepotLatitude = company.Value.Latitude; trip.DepotLongitude = company.Value.Longitude;
            trip.DepotLocationSource = company.Value.VerificationSource;
        }
        else
        {
            if (trip.DepotReturnStartedAt is null || trip.DepotReturnedAt is not null || now < trip.DepotReturnStartedAt)
                throw new ConflictException("Cần bắt đầu về Kho trước khi xác nhận đã về; không ghi lặp.");
            trip.DepotReturnedAt = now;
        }
        Audit(actor, account.Role, id, action, new { trip.DepotReturnStartedAt, trip.DepotReturnEstimatedAt, trip.DepotReturnedAt,
            FailureDepotArrival=trip.Status==TripStatus.Failed?new { DriverId=driver.Id,ConfirmedAt=now,company.Value.Latitude,company.Value.Longitude,company.Value.VerificationSource }:null });
        db.IdempotencyRequests.Add(new() { AccountId = actor, HttpMethod = IdempotencyHttpMethod.Post,
            RequestPath = path, IdempotencyKey = key, RequestHash = hash, ProcessingStatus = IdempotencyProcessingStatus.Completed,
            ResponseStatusCode = 200, ResponseBody = JsonDocument.Parse("{\"saved\":true}"), CreatedAt = now, UpdatedAt = now,
            CompletedAt = now, ExpiresAt = now.AddDays(30) });
        await db.SaveChangesAsync(ct);
        await Logistics.Infrastructure.TransportRequests.RequestFulfillmentService.SyncTripAsync(db,id,actor,"Xác nhận hành trình về Kho",ct);
        await tx.CommitAsync(ct); db.ChangeTracker.Clear();
        return await ReadAsync(actor, id, ct);
    }
}
