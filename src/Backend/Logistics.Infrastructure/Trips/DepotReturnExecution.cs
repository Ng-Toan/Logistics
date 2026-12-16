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
    private async Task<string?> ReturnBlockAsync(Trip trip, Driver? driver, CancellationToken ct)
    {
        if (driver is null || driver.EmploymentStatus != DriverEmploymentStatus.Active) return "Không có quyền xác nhận hành trình này.";
        if(trip.Status==TripStatus.Failed)
        {
            if(!await FailurePerformerAsync(trip.Id,driver.AccountId,ct))return "Chỉ tài xế thực hiện chuyến lúc thất bại được xác nhận đã về Kho.";
            if(!company.Value.Verified)return "Cần địa điểm Kho đã xác minh; liên hệ điều phối để cấu hình Kho.";
            if(!await db.Database.SqlQuery<bool>($"SELECT public.log39_empty_failed_trip({trip.Id},{driver.Id}) AS \"Value\"").SingleAsync(ct))
                return "Chỉ xác nhận đã về Kho khi không còn hàng trên xe và chưa thực hiện chuyến khác. Nếu còn hàng, thực hiện bàn giao hàng sau sự cố.";
            return null;
        }
        var assignments = await db.TripAssignments.AsNoTracking().Where(a => a.TripId == trip.Id).ToArrayAsync(ct);
        var stops = await db.TripStops.AsNoTracking().Where(s => s.TripId == trip.Id).ToArrayAsync(ct);
        var expected = await db.RequestStops.AsNoTracking().Where(s => s.RequestId == trip.RequestId).Select(s => s.Id).ToArrayAsync(ct);
        if (trip.WorkCompletedAt is null || ActualCompletionEvidence.Resolve(trip, driver.Id, assignments, stops, expected, clock.GetUtcNow()) is null)
            return "Cần hoàn tất công việc và có đủ căn cứ thực tế trước khi về Kho.";
        if (trip.WorkEndSource?.StartsWith("Company:", StringComparison.Ordinal) == true)
            return "Nhiệm vụ đã kết thúc tại Kho sau bàn giao hàng.";
        if (trip.DepotReturnStartedAt is null && !company.Value.Verified) return "Chưa có địa điểm Kho đã xác minh để tính hành trình.";
        if (trip.DepotReturnDriverId is { } owner && owner != driver.Id) return "Không có quyền xác nhận hành trình này.";
        // A saved return keeps its origin and route, but newer actual work can
        // invalidate permission to use or confirm that origin.
        if (trip.DepotReturnedAt is null && await ReturnOriginBlockAsync(trip, driver.Id, ct) is { } originBlock)
            return originBlock;
        if (await db.TripAssignments.AnyAsync(a => a.DriverId == driver.Id && a.TripId != trip.Id && a.IsCurrent
            && (a.Trip.ActualStartAt != null || (a.ConnectionSourceTripId == trip.Id && a.ConnectionMode == "Direct")), ct))
            return "Đã có nhiệm vụ nối thẳng hoặc công việc khác đang thực hiện. Cần điều phối kiểm tra lại chuỗi.";
        if (await db.Trips.AnyAsync(t => t.Id != trip.Id && t.DepotReturnDriverId == driver.Id
            && t.DepotReturnStartedAt != null && t.DepotReturnedAt == null, ct)) return "Đang có hành trình về Kho khác chưa xác nhận.";
        return null;
    }

    private async Task<string?> ReturnOriginBlockAsync(Trip source, long driver, CancellationToken ct)
    {
        const string ambiguous = "Không xác định được duy nhất nguồn bắt đầu về Kho do căn cứ thực hiện thiếu hoặc mâu thuẫn. Hãy tải lại công việc hiện hành và liên hệ điều phối.";
        const string stale = "Chuyến cũ này không còn là nguồn bắt đầu về Kho vì tài xế đã thực hiện công việc khác hoặc các mốc thực tế chồng lấn. Hãy tải lại công việc hiện hành và liên hệ điều phối.";
        var ids = await db.TripAssignments.AsNoTracking().Where(a => a.DriverId == driver && a.TripId != source.Id)
            .Select(a => a.TripId).Distinct().ToArrayAsync(ct);
        if (ids.Length == 0) return null;
        var trips = await db.Trips.AsNoTracking().Where(t => ids.Contains(t.Id)).ToArrayAsync(ct);
        var assignments = await db.TripAssignments.AsNoTracking().Where(a => ids.Contains(a.TripId)).ToArrayAsync(ct);
        var stops = await db.TripStops.AsNoTracking().Where(s => ids.Contains(s.TripId)).ToArrayAsync(ct);
        var requestIds = trips.Select(t => t.RequestId).ToArray();
        var expected = await db.RequestStops.AsNoTracking().Where(s => requestIds.Contains(s.RequestId)).ToArrayAsync(ct);
        var resultTrips = await db.StopCargoResults.AsNoTracking().Where(r => ids.Contains(r.TripStop.TripId)
            && (r.ActualQuantity != null || r.ActualWeightKg != null || r.ResultStatus != StopCargoResultStatus.Pending))
            .Select(r => r.TripStop.TripId).Distinct().ToArrayAsync(ct);
        foreach (var other in trips)
        {
            var history = assignments.Where(a => a.TripId == other.Id).ToArray();
            var visits = stops.Where(s => s.TripId == other.Id).ToArray();
            var actual = history.Any(a => a.DriverId == driver && a.StartedAt != null)
                || other.ActualStartAt != null || other.WorkCompletedAt != null || other.CompletedAt != null || other.CustomerCompletedAt != null
                || visits.Any(s => s.Status != TripStopStatus.Pending || s.ArrivedAt != null || s.ServiceStartedAt != null
                    || s.CompletedAt != null || s.ActualSequence != null) || resultTrips.Contains(other.Id);
            if (!actual) continue; // An unstarted future assignment is not actual work.
            if (other.ActualStartAt >= source.WorkCompletedAt && history.Any(a => a.DriverId == driver
                && a.StartedAt >= a.AssignedAt && a.StartedAt == other.ActualStartAt)) return stale;
            var ended = other.Status == TripStatus.Failed
                ? await FailedTripLocation.ReadHistoricalEndAsync(db, other.Id, driver, ct)
                : ActualCompletionEvidence.Resolve(other, driver, history, visits,
                    expected.Where(s => s.RequestId == other.RequestId).Select(s => s.Id).ToArray(), clock.GetUtcNow())?.CompletedAt;
            if (other.ActualStartAt is null || source.ActualStartAt is null || ended is null) return ambiguous;
            // Every other actual job must be a proven, non-overlapping predecessor.
            // IDs, creation order and planned times cannot establish the current origin.
            if (other.ActualStartAt >= source.ActualStartAt || ended > source.ActualStartAt)
                return stale;
        }
        return null;
    }

    private async Task<ExecutionDepotReturn> DepotReturnViewAsync(Trip trip, Driver? driver, CancellationToken ct)
    {
        var reason = await ReturnBlockAsync(trip, driver, ct);
        if(trip.Status==TripStatus.Failed)
        {
            var actual=driver is null?null:await FailedTripLocation.ReadAsync(db,trip.Id,driver.Id,ct);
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
