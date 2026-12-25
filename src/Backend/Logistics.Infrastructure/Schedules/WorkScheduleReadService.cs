using Logistics.Application.Abstractions.Schedules;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Schedules;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Schedules;

internal sealed class WorkScheduleReadService(LogisticsDbContext db) : IWorkScheduleReadService
{
    public async Task<WorkScheduleWeekResponse> GetMyPublishedWeekAsync(
        long driverAccountId, DateOnly date, CancellationToken cancellationToken = default)
    {
        var daysSinceMonday = ((int)date.DayOfWeek + 6) % 7;
        var weekStart = date.AddDays(-daysSinceMonday);
        var weekEnd = weekStart.AddDays(6);
        var driverId = await db.Drivers.AsNoTracking()
            .Where(driver => driver.AccountId == driverAccountId)
            .Select(driver => driver.Id).SingleOrDefaultAsync(cancellationToken);
        if (driverId == 0)
            throw new NotFoundException("Không tìm thấy hồ sơ Driver của tài khoản đang đăng nhập.");

        var schedules = await db.WorkSchedules.AsNoTracking()
            .Where(schedule => schedule.PeriodStart <= weekEnd && schedule.PeriodEnd >= weekStart)
            .Take(2).ToListAsync(cancellationToken);
        if (schedules.Count > 1)
            throw new ConflictException("Tuần này có nhiều lịch. Cần xử lý dữ liệu trùng.");
        var schedule = schedules.SingleOrDefault();
        if (schedule is null || schedule.Status != WorkScheduleStatus.Published)
            return new WorkScheduleWeekResponse(weekStart, weekEnd, null, []);
        if (schedule.PeriodStart != weekStart || schedule.PeriodEnd != weekEnd)
            throw new ConflictException("Kỳ lịch hiện có không đúng thứ Hai đến Chủ nhật.");

        var entries = await db.WorkScheduleEntries.AsNoTracking()
            .Where(entry => entry.WorkScheduleId == schedule.Id && entry.DriverId == driverId)
            .Include(entry => entry.Driver)
            .ThenInclude(driver => driver.VehicleType)
            .OrderBy(entry => entry.StartAt).ToListAsync(cancellationToken);
        return new WorkScheduleWeekResponse(weekStart, weekEnd,
            new WorkScheduleHeaderResponse(schedule.Id, schedule.ScheduleCode,
                "PUBLISHED", schedule.PublishedAt, schedule.RowVersion),
            entries.Select(entry => new WorkScheduleEntryResponse(
                entry.Id, entry.DriverId, entry.Driver.DriverCode, entry.Driver.FullName,
                EntryTypeCode(entry.EntryType), entry.ShiftType?.ToString().ToUpperInvariant(),
                entry.StartAt, entry.EndAt, entry.Note, entry.RowVersion)
            {
                VehicleTypeCode = entry.Driver.VehicleType?.Code,
                VehicleTypeName = entry.Driver.VehicleType?.Name,
                VehicleTypeMaxWeightKg = entry.Driver.VehicleType?.MaximumWeightKg
            }).ToArray());
    }

    public async Task<WorkScheduleWeekResponse> GetWeekAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        var daysSinceMonday = ((int)date.DayOfWeek + 6) % 7;
        var weekStart = date.AddDays(-daysSinceMonday);
        var weekEnd = weekStart.AddDays(6);

        // Older data may contain a non-week period. Do not silently hide an
        // overlapping schedule or choose one of several headers.
        var schedules = await db.WorkSchedules.AsNoTracking()
            .Where(schedule => schedule.PeriodStart <= weekEnd
                && schedule.PeriodEnd >= weekStart)
            .Take(2)
            .ToListAsync(cancellationToken);

        if (schedules.Count > 1)
            throw new ConflictException("Tuần này có nhiều lịch. Cần xử lý dữ liệu trùng trước khi tiếp tục.");

        var schedule = schedules.SingleOrDefault();
        if (schedule is null)
            return new WorkScheduleWeekResponse(weekStart, weekEnd, null, []);

        if (schedule.PeriodStart != weekStart || schedule.PeriodEnd != weekEnd)
            throw new ConflictException("Kỳ lịch hiện có không đúng thứ Hai đến Chủ nhật. Cần kiểm tra dữ liệu lịch.");

        var entries = await db.WorkScheduleEntries.AsNoTracking()
            .Where(entry => entry.WorkScheduleId == schedule.Id)
            .Include(entry => entry.Driver)
            .ThenInclude(driver => driver.VehicleType)
            .OrderBy(entry => entry.StartAt)
            .ThenBy(entry => entry.Driver.DriverCode)
            .ToListAsync(cancellationToken);

        return new WorkScheduleWeekResponse(
            weekStart,
            weekEnd,
            new WorkScheduleHeaderResponse(
                schedule.Id,
                schedule.ScheduleCode,
                schedule.Status == WorkScheduleStatus.Published ? "PUBLISHED" : "DRAFT",
                schedule.PublishedAt,
                schedule.RowVersion),
            entries.Select(entry => new WorkScheduleEntryResponse(
                entry.Id,
                entry.DriverId,
                entry.Driver.DriverCode,
                entry.Driver.FullName,
                EntryTypeCode(entry.EntryType),
                entry.ShiftType?.ToString().ToUpperInvariant(),
                entry.StartAt,
                entry.EndAt,
                entry.Note,
                entry.RowVersion)
            {
                VehicleTypeCode = entry.Driver.VehicleType?.Code,
                VehicleTypeName = entry.Driver.VehicleType?.Name,
                VehicleTypeMaxWeightKg = entry.Driver.VehicleType?.MaximumWeightKg
            }).ToArray());
    }

    private static string EntryTypeCode(ScheduleEntryType entryType) => entryType switch
    {
        ScheduleEntryType.Shift => "SHIFT",
        ScheduleEntryType.Leave => "LEAVE",
        ScheduleEntryType.DayOff => "DAY_OFF",
        _ => throw new InvalidOperationException("Loại mục lịch không hợp lệ.")
    };
}
