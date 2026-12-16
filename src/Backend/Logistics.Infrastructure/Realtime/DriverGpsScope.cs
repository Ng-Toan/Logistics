using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Realtime;

// Shared by capability reads and the locked GPS write path. A finished assignment
// grants only the saved, unfinished return journey, never general execution rights.
internal static class DriverGpsScope
{
    internal sealed record Scope(Trip Trip, Driver Driver, TripAssignment Assignment, string Basis, bool Returning);

    internal static async Task<Scope> ReadAsync(LogisticsDbContext db, long actor, long tripId, CancellationToken ct,
        CompanyHandoverOptions? depot = null)
    {
        var driver = await db.Drivers.AsNoTracking().SingleOrDefaultAsync(d => d.AccountId == actor
            && d.Account.Role == AccountRole.Driver && d.Account.Status == AccountStatus.Active
            && !d.Account.MustChangePassword && d.EmploymentStatus == DriverEmploymentStatus.Active, ct)
            ?? throw new ForbiddenException("Tài khoản không phải Driver đang hoạt động.");
        var trip = await db.Trips.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tripId, ct)
            ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var returning = trip.ActualStartAt != null && trip.WorkCompletedAt != null && trip.DepotReturnStartedAt != null
            && trip.DepotReturnedAt == null && trip.DepotReturnDriverId == driver.Id;
        var assignments = await db.TripAssignments.AsNoTracking().Where(a => a.TripId == tripId && a.DriverId == driver.Id
            && (returning ? a.StartedAt == trip.ActualStartAt && a.EndedAt == trip.WorkCompletedAt
                : a.IsCurrent && a.EndedAt == null && trip.CurrentDriverId == driver.Id)).ToArrayAsync(ct);
        if (assignments.Length != 1) throw new ForbiddenException("Driver không được gửi vị trí cho chuyến này.");
        if (!returning && (trip.ActualStartAt == null || trip.WorkCompletedAt != null
            || trip.Status is not (TripStatus.InProgress or TripStatus.Paused)))
            throw new ForbiddenException("Chỉ gửi GPS khi đang thực hiện hoặc đang về Kho đã được xác nhận bắt đầu.");
        if (returning && (trip.WorkEndSource?.StartsWith("TripStop:", StringComparison.Ordinal) != true
            || trip.DepotLatitude == null || trip.DepotLongitude == null
            || await db.TripAssignments.AsNoTracking().AnyAsync(a => a.DriverId == driver.Id && a.TripId != tripId
                && (a.StartedAt >= trip.WorkCompletedAt || (a.IsCurrent && (a.Trip.ActualStartAt != null
                    || (a.ConnectionSourceTripId == tripId && a.ConnectionMode == "Direct")))), ct)))
            throw new ForbiddenException("Chuyến cũ không còn là nguồn GPS hiện hành. Hãy tải lại công việc.");
        if (returning && !await db.Database.SqlQuery<bool>($"SELECT COALESCE(public.is_current_depot_return_source({tripId},{driver.Id}),false) AS \"Value\"").SingleAsync(ct))
            throw new ForbiddenException("Căn cứ thực tế của nguồn về Kho thiếu, mâu thuẫn hoặc đã lỗi thời. Hãy tải lại công việc hiện hành.");
        var stops = await db.TripStops.AsNoTracking().Where(s => s.TripId == tripId).OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.RequestStopId, s.Latitude, s.Longitude, s.Status, s.ArrivedAt, s.ServiceStartedAt, s.CompletedAt }).ToArrayAsync(ct);
        var request = await db.TransportRequests.AsNoTracking().Where(r => r.Id == trip.RequestId)
            .Select(r => new { r.RowVersion }).SingleAsync(ct);
        var returnHistory = returning ? await Logistics.Infrastructure.Trips.DepotReturnHistory.ReadBasisAsync(db, driver.Id, ct) : null;
        var basis = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            trip.Id, trip.RowVersion, trip.PlanningBasis, trip.PlanningSnapshot, trip.DepotReturnStartedAt,
            trip.DepotLatitude, trip.DepotLongitude, trip.WorkEndLatitude, trip.WorkEndLongitude,
            Assignment = assignments[0].Id, assignments[0].ChainBasis, stops, request, returnHistory,
            Depot = depot is null ? null : new { depot.Verified, depot.Latitude, depot.Longitude, depot.VerificationSource }
        })));
        return new(trip, driver, assignments[0], basis, returning);
    }
}
