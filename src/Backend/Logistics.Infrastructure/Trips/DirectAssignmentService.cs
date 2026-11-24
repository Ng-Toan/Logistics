using Logistics.Infrastructure.TransportRequests;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed class DirectAssignmentService(LogisticsDbContext db, TimeProvider clock) : IDirectAssignmentService
{
    public async Task<long> AssignAsync(long tripId, long driverId, long actorId, CancellationToken cancellationToken)
    {
        if (tripId <= 0 || driverId <= 0) throw new BadRequestException("Chuyến và tài xế phải hợp lệ.");
        if (!await db.Accounts.AnyAsync(a => a.Id == actorId && a.Role == AccountRole.Admin
            && a.Status == AccountStatus.Active && !a.MustChangePassword, cancellationToken))
            throw new ForbiddenException("Chỉ quản trị viên đang hoạt động được phân công.");
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var trip = (await db.Trips.FromSqlInterpolated($"SELECT * FROM public.trips WHERE trip_id = {tripId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault() ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var driver = (await db.Drivers.FromSqlInterpolated($"SELECT * FROM public.drivers WHERE driver_id = {driverId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault() ?? throw new NotFoundException("Không tìm thấy tài xế.");
        if (trip.Status != TripStatus.WaitingAssignment || trip.CurrentDriverId is not null || trip.ActualStartAt is not null)
            throw new BadRequestException("Chỉ phân công trực tiếp chuyến đang chờ và chưa khởi hành.");
        await EnsureEligibleAsync(trip, driver, cancellationToken);
        var assignment = new TripAssignment { TripId = tripId, DriverId = driverId, AssignedAt = clock.GetUtcNow(), IsCurrent = true };
        db.TripAssignments.Add(assignment);
        await db.SaveChangesAsync(cancellationToken);
        // The database synchronizes current_driver_id from the inserted assignment.
        await db.Entry(trip).ReloadAsync(cancellationToken);
        trip.Status = TripStatus.Assigned;
        db.AuditLogs.Add(new AuditLog { ActorAccountId = actorId, ActorType = AuditActorType.Admin,
            Action = "TRIP_ASSIGNED", EntityType = "TRIP", EntityId = tripId,
            Description = $"Phân công trực tiếp tài xế {driverId}.", CreatedAt = clock.GetUtcNow() });
        await db.SaveChangesAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.direct_assignment_outbox(assignment_id,driver_account_id)
            VALUES ({assignment.Id},{driver.AccountId})
            """, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return assignment.Id;
    }
    private async Task EnsureEligibleAsync(Trip trip, Driver driver, CancellationToken cancellationToken)
    {
        if (trip.PlannedEndAt is not DateTimeOffset end || end <= trip.PlannedStartAt)
            throw new BadRequestException("Chuyến cần khoảng thời gian dự kiến hợp lệ.");
        var request = await db.TransportRequests.Active().AsNoTracking().SingleOrDefaultAsync(r => r.Id == trip.RequestId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
        if (request.Status != TransportRequestStatus.ReadyForDispatch || request.ApprovedAt is null)
            throw new BadRequestException("Yêu cầu chưa sẵn sàng điều phối.");
        var account = await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == driver.AccountId, cancellationToken);
        if (account.Role != AccountRole.Driver || account.Status != AccountStatus.Active || account.MustChangePassword ||
            driver.EmploymentStatus != DriverEmploymentStatus.Active ||
            driver.VehicleTypeId is null)
            throw new BadRequestException("Driver hoặc tài khoản không sẵn sàng.");
        var vehicle = await db.VehicleTypes.AsNoTracking().SingleAsync(v => v.Id == driver.VehicleTypeId, cancellationToken);
        var localEnd = TimeZoneInfo.ConvertTime(end, TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"));
        if (!vehicle.IsActive || driver.LicenseExpiresAt < DateOnly.FromDateTime(localEnd.DateTime) ||
            vehicle.MaximumWeightKg < request.TotalWeightKg || vehicle.MaximumVolumeM3 < request.TotalVolumeM3)
            throw new BadRequestException("Loại xe, tải trọng hoặc giấy phép không phù hợp.");
        if (!await db.WorkScheduleEntries.AsNoTracking().AnyAsync(e => e.DriverId == driver.Id &&
            e.EntryType == ScheduleEntryType.Shift && e.WorkSchedule.Status == WorkScheduleStatus.Published &&
            e.StartAt <= trip.PlannedStartAt && e.EndAt >= end, cancellationToken))
            throw new BadRequestException("Chuyến không nằm trọn trong ca đã công bố.");
        if (await db.TripAssignments.AsNoTracking().AnyAsync(a => a.DriverId == driver.Id && a.IsCurrent &&
            a.Trip.Status != TripStatus.Completed && a.Trip.PlannedEndAt > trip.PlannedStartAt &&
            a.Trip.PlannedStartAt < end, cancellationToken))
            throw new BadRequestException("Driver đã có chuyến trùng thời gian.");
    }
}
