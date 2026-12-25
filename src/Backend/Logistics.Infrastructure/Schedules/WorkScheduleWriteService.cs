using System.Data;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Notifications;
using Logistics.Contracts.Schedules;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Logistics.Infrastructure.Schedules;

internal sealed class WorkScheduleWriteService(
    LogisticsDbContext db,
    IWorkScheduleReadService reader,
    TimeProvider clock,
    INotificationWriter? notifications = null) : IWorkScheduleWriteService
{
    private static readonly TimeZoneInfo Vietnam = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");

    public async Task<WorkScheduleWeekResponse> CreateAsync(
        CreateWorkScheduleRequest request, long adminAccountId, CancellationToken cancellationToken = default)
    {
        if (request.WeekStart.DayOfWeek != DayOfWeek.Monday)
            throw new BadRequestException("Kỳ lịch phải bắt đầu vào thứ Hai.");
        if (request.Entries is null || !request.Entries.Any(x => x.EntryType == "SHIFT"))
            throw new BadRequestException("Bản nháp phải có ít nhất một ca được phân cho tài xế.");
        if (request.Entries.Count > 500)
            throw new BadRequestException("Một lần tạo lịch chỉ nhận tối đa 500 mục.");
        EnsureWeekNotStarted(request.WeekStart);

        await using var tx = await BeginReadCommittedTransactionAsync(cancellationToken);
        try
        {
            var schedule = new WorkSchedule
            {
                ScheduleCode = $"SCH{request.WeekStart:yyyyMMdd}",
                PeriodStart = request.WeekStart,
                PeriodEnd = request.WeekStart.AddDays(6),
                Status = WorkScheduleStatus.Draft
            };
            db.WorkSchedules.Add(schedule);
            await db.SaveChangesAsync(cancellationToken);

            // Lock all distinct input drivers ascending FOR UPDATE before reading vehicle eligibility
            // or writing any entry, matching trigger lock modes and preventing lock-upgrade deadlocks.
            var distinctDriverIds = request.Entries
                .Select(x => x.DriverId)
                .Where(id => id > 0)
                .Distinct()
                .OrderBy(id => id)
                .ToArray();
            await LockDriversForUpdateAsync(distinctDriverIds, cancellationToken);
            EnsureWeekNotStarted(request.WeekStart);

            foreach (var item in request.Entries.OrderBy(x => x.DriverId).ThenBy(x => x.StartAt))
            {
                var entry = await BuildEntryAsync(schedule, item, cancellationToken);
                db.WorkScheduleEntries.Add(entry);
                await db.SaveChangesAsync(cancellationToken);
            }
            AddAudit(adminAccountId, "SCHEDULE_CREATED", schedule.Id, "Tạo lịch nháp có phân ca.");
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return await reader.GetWeekAsync(schedule.PeriodStart, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            throw MapDatabaseError(pg);
        }
    }

    public async Task<WorkScheduleWeekResponse> AddEntryAsync(
        long scheduleId, AddWorkScheduleEntryRequest request, long adminAccountId, CancellationToken cancellationToken = default)
    {
        await using var tx = await BeginReadCommittedTransactionAsync(cancellationToken);
        try
        {
            var schedule = await LockScheduleAsync(scheduleId, cancellationToken);
            var reason = ValidateReason(schedule, request.Reason);
            var entryInput = request.Entry
                ?? throw new BadRequestException("Tài xế hoặc khoảng thời gian không hợp lệ.");
            if (entryInput.DriverId > 0)
            {
                await LockDriversForUpdateAsync([entryInput.DriverId], cancellationToken);
            }
            var entry = await BuildEntryAsync(schedule, entryInput, cancellationToken);
            db.WorkScheduleEntries.Add(entry);
            await db.SaveChangesAsync(cancellationToken);
            AddAudit(adminAccountId, "SCHEDULE_ENTRY_ADDED", entry.Id, "Thêm mục lịch làm việc.", "WORK_SCHEDULE_ENTRY", reason);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return await reader.GetWeekAsync(schedule.PeriodStart, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            throw MapDatabaseError(pg);
        }
    }

    public async Task<WorkScheduleWeekResponse> UpdateEntryAsync(
        long scheduleId, long entryId, UpdateWorkScheduleEntryRequest request,
        long adminAccountId, CancellationToken cancellationToken = default)
    {
        await using var tx = await BeginReadCommittedTransactionAsync(cancellationToken);
        try
        {
            var schedule = await LockScheduleAsync(scheduleId, cancellationToken);
            var reason = ValidateReason(schedule, request.Reason);
            var entry = await LockEntryAsync(scheduleId, entryId, cancellationToken);
            if (entry.RowVersion != request.RowVersion)
                throw new ConflictException("Mục lịch đã thay đổi. Hãy tải lại trước khi sửa.");

            var entryInput = request.Entry
                ?? throw new BadRequestException("Tài xế hoặc khoảng thời gian không hợp lệ.");
            var driversToLock = entryInput.DriverId > 0
                ? new[] { entry.DriverId, entryInput.DriverId }
                : new[] { entry.DriverId };
            await LockDriversForUpdateAsync(driversToLock, cancellationToken);

            EnsureFuture(entry.StartAt);
            var replacement = await BuildEntryAsync(schedule, entryInput, cancellationToken, entry.Id);
            entry.DriverId = replacement.DriverId;
            entry.EntryType = replacement.EntryType;
            entry.ShiftType = replacement.ShiftType;
            entry.StartAt = replacement.StartAt;
            entry.EndAt = replacement.EndAt;
            entry.Note = replacement.Note;
            await db.SaveChangesAsync(cancellationToken);
            await EnsureHasShiftAsync(scheduleId, cancellationToken);
            AddAudit(adminAccountId, "SCHEDULE_ENTRY_UPDATED", entry.Id, "Sửa mục lịch làm việc.", "WORK_SCHEDULE_ENTRY", reason);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return await reader.GetWeekAsync(schedule.PeriodStart, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Mục lịch đã thay đổi. Hãy tải lại trước khi sửa.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            throw MapDatabaseError(pg);
        }
    }

    public async Task<WorkScheduleWeekResponse> DeleteEntryAsync(
        long scheduleId, long entryId, DeleteWorkScheduleEntryRequest request, long adminAccountId,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await BeginReadCommittedTransactionAsync(cancellationToken);
        try
        {
            var schedule = await LockScheduleAsync(scheduleId, cancellationToken);
            var reason = ValidateReason(schedule, request.Reason);
            var entry = await LockEntryAsync(scheduleId, entryId, cancellationToken);
            if (entry.RowVersion != request.RowVersion)
                throw new ConflictException("Mục lịch đã thay đổi. Hãy tải lại trước khi xóa.");
            EnsureFuture(entry.StartAt);
            db.WorkScheduleEntries.Remove(entry);
            await db.SaveChangesAsync(cancellationToken);
            await EnsureHasShiftAsync(scheduleId, cancellationToken);
            AddAudit(adminAccountId, "SCHEDULE_ENTRY_DELETED", entryId, "Xóa mục lịch làm việc.", "WORK_SCHEDULE_ENTRY", reason);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return await reader.GetWeekAsync(schedule.PeriodStart, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Mục lịch đã thay đổi. Hãy tải lại trước khi xóa.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            throw MapDatabaseError(pg);
        }
    }

    public async Task<CreateScheduleDayOffResponse> CreateDayOffAsync(
        CreateScheduleDayOffRequest request, long adminAccountId,
        CancellationToken cancellationToken = default)
    {
        if (request.EndDate < request.StartDate || request.EndDate.Year == 9999)
            throw new BadRequestException("Khoảng ngày nghỉ không hợp lệ.");
        if (request.EndDate.DayNumber - request.StartDate.DayNumber >= 31)
            throw new BadRequestException("Một lần thêm ngày nghỉ lễ chỉ được chọn tối đa 31 ngày.");
        if (request.AllDrivers == request.DriverId.HasValue || request.DriverId is <= 0)
            throw new BadRequestException("Hãy chọn một tài xế hoặc tất cả tài xế chưa nghỉ việc.");
        var holidayName = request.HolidayName?.Trim();
        if (ScheduleTextValidation.HolidayNameError(holidayName) is {} holidayError)
            throw new BadRequestException(holidayError);
        if (ScheduleTextValidation.ReasonError(request.Reason) is {} reasonError)
            throw new BadRequestException(reasonError);

        var segments = new List<(DateOnly Week, DateTimeOffset Start, DateTimeOffset End)>();
        var current = request.StartDate;
        while (current <= request.EndDate)
        {
            var week = current.AddDays(-(((int)current.DayOfWeek + 6) % 7));
            var through = current.AddDays(Math.Min(6 - (current.DayNumber - week.DayNumber),
                request.EndDate.DayNumber - current.DayNumber));
            var start = new DateTimeOffset(current.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
            var end = new DateTimeOffset(through.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7))
                .AddDays(1).AddTicks(-10);
            segments.Add((week, start, end));
            if (through == request.EndDate) break;
            current = through.AddDays(1);
        }
        EnsureFuture(segments[0].Start);

        await using var tx = await BeginReadCommittedTransactionAsync(cancellationToken);
        try
        {
            var missing = new List<DateOnly>();
            var schedules = new Dictionary<DateOnly, WorkSchedule>();
            var reasons = new Dictionary<DateOnly, string?>();
            foreach (var segment in segments)
            {
                var schedule = (await db.WorkSchedules.FromSqlInterpolated(
                    $"SELECT * FROM public.work_schedules WHERE period_start = {segment.Week} FOR UPDATE")
                    .ToListAsync(cancellationToken)).SingleOrDefault();
                if (schedule is null)
                {
                    missing.Add(segment.Week);
                    continue;
                }
                schedules.Add(segment.Week, schedule);
                reasons.Add(segment.Week, ValidateReason(schedule, request.Reason));
            }
            if (missing.Count > 0)
                throw new BusinessRuleException("Hãy tạo lịch có phân ca cho tuần bắt đầu "
                    + string.Join(", ", missing.Select(x => x.ToString("dd/MM/yyyy")))
                    + " trước khi thêm ngày nghỉ lễ. Chưa lưu mục nào.");

            var drivers = request.AllDrivers
                ? await db.Drivers.FromSqlRaw(
                    "SELECT * FROM public.drivers WHERE employment_status <> 'TERMINATED' ORDER BY driver_id FOR UPDATE")
                    .ToListAsync(cancellationToken)
                : await db.Drivers.FromSqlInterpolated(
                    $"SELECT * FROM public.drivers WHERE driver_id = {request.DriverId!.Value} FOR UPDATE")
                    .ToListAsync(cancellationToken);
            if (drivers.Count == 0 || drivers.Any(x => x.EmploymentStatus == DriverEmploymentStatus.Terminated))
                throw new BusinessRuleException("Không có tài xế chưa nghỉ việc hợp lệ để thêm ngày nghỉ.");
            var driverIds = drivers.Select(x => x.Id).ToArray();
            foreach (var segment in segments)
            {
                var utcStart = segment.Start.ToUniversalTime();
                var utcEnd = segment.End.ToUniversalTime();
                var conflict = await db.WorkScheduleEntries.AsNoTracking()
                    .Where(e => driverIds.Contains(e.DriverId)
                        && e.StartAt < utcEnd && e.EndAt > utcStart)
                    .Select(e => new { e.Driver.FullName, e.StartAt, e.EntryType })
                    .FirstOrDefaultAsync(cancellationToken);
                if (conflict is not null)
                    throw new BusinessRuleException($"Tài xế {conflict.FullName} đã có ca hoặc khoảng nghỉ trùng ngày "
                        + $"{conflict.StartAt.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy}. "
                        + "Hãy xử lý lịch/chuyến liên quan trước; chưa lưu mục nào.");
            }

            var created = new List<(WorkScheduleEntry Entry, DateOnly Week)>();
            foreach (var driver in drivers)
            foreach (var segment in segments)
            {
                var entry = new WorkScheduleEntry
                {
                    WorkScheduleId = schedules[segment.Week].Id,
                    DriverId = driver.Id,
                    EntryType = ScheduleEntryType.DayOff,
                    StartAt = segment.Start.ToUniversalTime(),
                    EndAt = segment.End.ToUniversalTime(),
                    Note = holidayName
                };
                db.WorkScheduleEntries.Add(entry);
                created.Add((entry, segment.Week));
            }
            await db.SaveChangesAsync(cancellationToken);
            foreach (var item in created)
                AddAudit(adminAccountId, "SCHEDULE_DAY_OFF_ADDED", item.Entry.Id,
                    $"Thêm ngày nghỉ lễ: {holidayName}.", "WORK_SCHEDULE_ENTRY", reasons[item.Week]);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new CreateScheduleDayOffResponse(created.Count, segments.Select(x => x.Week).ToArray());
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            throw MapDatabaseError(pg);
        }
    }

    public async Task<WorkScheduleWeekResponse> PublishAsync(
        long scheduleId, PublishWorkScheduleRequest request, long adminAccountId,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await BeginReadCommittedTransactionAsync(cancellationToken);
        try
        {
            var schedule = await LockScheduleAsync(scheduleId, cancellationToken);
            if (schedule.RowVersion != request.RowVersion)
                throw new ConflictException("Lịch đã thay đổi. Hãy tải lại trước khi công bố.");
            if (schedule.Status != WorkScheduleStatus.Draft)
                throw new BusinessRuleException("Chỉ có thể công bố lịch đang là bản nháp.");

            // Include LEAVE and DAY_OFF drivers because the parent-update trigger locks all entry drivers.
            var allEntryDriverIds = await db.WorkScheduleEntries.AsNoTracking()
                .Where(e => e.WorkScheduleId == scheduleId)
                .Select(e => e.DriverId)
                .Distinct()
                .OrderBy(id => id)
                .ToArrayAsync(cancellationToken);
            await LockDriversForUpdateAsync(allEntryDriverIds, cancellationToken);

            EnsureWeekNotStarted(schedule.PeriodStart);
            await EnsureHasShiftAsync(scheduleId, cancellationToken);

            var shiftRows = await db.WorkScheduleEntries.AsNoTracking()
                .Where(e => e.WorkScheduleId == scheduleId && e.EntryType == ScheduleEntryType.Shift)
                .Select(e => new
                {
                    e.DriverId,
                    e.Driver.FullName,
                    e.Driver.AccountId,
                    e.ShiftType,
                    e.Driver.EmploymentStatus,
                    AccountStatus = e.Driver.Account.Status,
                    AccountRole = e.Driver.Account.Role,
                    VehicleTypeCode = e.Driver.VehicleType != null ? e.Driver.VehicleType.Code : null,
                    VehicleTypeMaxWeightKg = e.Driver.VehicleType != null
                        ? (decimal?)e.Driver.VehicleType.MaximumWeightKg
                        : null
                })
                .ToArrayAsync(cancellationToken);

            if (shiftRows.Any(row => row.EmploymentStatus != DriverEmploymentStatus.Active
                    || row.AccountStatus != AccountStatus.Active
                    || row.AccountRole != AccountRole.Driver))
                throw new BusinessRuleException("Lịch có tài xế đã nghỉ việc hoặc tài khoản bị khóa. Hãy điều chỉnh trước khi công bố.");

            if (shiftRows
                .Select(row => new { row.DriverId, row.ShiftType })
                .Distinct()
                .GroupBy(row => row.DriverId)
                .Any(group => group.Count() > 1))
                throw new BusinessRuleException("Mỗi tài xế chỉ được làm một loại ca trong cùng tuần.");

            var invalidHeavyEntry = shiftRows.FirstOrDefault(row =>
                !WorkScheduleShiftRules.IsShiftAllowedForVehicle(
                    "SHIFT",
                    row.ShiftType?.ToString(),
                    row.VehicleTypeCode,
                    row.VehicleTypeMaxWeightKg));
            if (invalidHeavyEntry is not null)
                throw new BusinessRuleException(
                    WorkScheduleShiftRules.HeavyVehicleNightOnlyMessage(invalidHeavyEntry.FullName)
                    + " Hãy điều chỉnh trước khi công bố.");

            schedule.Status = WorkScheduleStatus.Published;
            schedule.PublishedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            AddAudit(adminAccountId, "SCHEDULE_PUBLISHED", schedule.Id, "Công bố lịch làm việc.");
            var shiftDriverAccountIds = shiftRows
                .Select(row => row.AccountId)
                .Distinct()
                .OrderBy(id => id)
                .ToArray();

            if (shiftDriverAccountIds.Length > 0)
            {
                var writer = notifications ?? new NotificationWriter(db, clock);
                await writer.AddForAccountsAsync(
                    shiftDriverAccountIds,
                    NotificationType.Schedule,
                    $"Lịch làm việc tuần {schedule.PeriodStart:dd/MM} – {schedule.PeriodEnd:dd/MM}",
                    $"Lịch làm việc {schedule.ScheduleCode} từ {schedule.PeriodStart:dd/MM/yyyy} đến {schedule.PeriodEnd:dd/MM/yyyy} đã được công bố.",
                    "WORK_SCHEDULE",
                    schedule.Id,
                    cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return await reader.GetWeekAsync(schedule.PeriodStart, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Lịch đã thay đổi. Hãy tải lại trước khi công bố.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            throw MapDatabaseError(pg);
        }
    }

    private Task<IDbContextTransaction> BeginReadCommittedTransactionAsync(CancellationToken ct) =>
        db.Database.IsRelational()
            ? db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : db.Database.BeginTransactionAsync(ct);

    private async Task LockDriversForUpdateAsync(IReadOnlyCollection<long> driverIds, CancellationToken ct)
    {
        if (!db.Database.IsRelational() || driverIds.Count == 0)
        {
            return;
        }

        var ordered = driverIds.Distinct().OrderBy(id => id).ToArray();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            SELECT driver_id
            FROM public.drivers
            WHERE driver_id = ANY(@ids)
            ORDER BY driver_id ASC
            FOR UPDATE
            """;
        var idsParameter = new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint)
        {
            Value = ordered
        };
        command.Parameters.Add(idsParameter);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            // Materialize all rows so PostgreSQL acquires FOR UPDATE in ascending driver_id order.
        }
    }

    private async Task<WorkSchedule> LockScheduleAsync(long id, CancellationToken ct) =>
        (await db.WorkSchedules.FromSqlInterpolated($"SELECT * FROM public.work_schedules WHERE work_schedule_id = {id} FOR UPDATE")
            .ToListAsync(ct)).SingleOrDefault()
        ?? throw new NotFoundException("Không tìm thấy lịch làm việc.");

    private async Task<WorkScheduleEntry> LockEntryAsync(long scheduleId, long entryId, CancellationToken ct) =>
        (await db.WorkScheduleEntries.FromSqlInterpolated($"SELECT * FROM public.work_schedule_entries WHERE work_schedule_entry_id = {entryId} AND work_schedule_id = {scheduleId} FOR UPDATE")
            .ToListAsync(ct)).SingleOrDefault()
        ?? throw new NotFoundException("Không tìm thấy mục lịch làm việc.");

    private async Task<WorkScheduleEntry> BuildEntryAsync(
        WorkSchedule schedule, WorkScheduleEntryInput input, CancellationToken ct, long? replacingId = null)
    {
        if (input is null || input.DriverId <= 0 || input.EndAt <= input.StartAt)
            throw new BadRequestException("Tài xế hoặc khoảng thời gian không hợp lệ.");
        var entryType = input.EntryType?.Trim().ToUpperInvariant() switch
        {
            "SHIFT" => ScheduleEntryType.Shift,
            "LEAVE" => ScheduleEntryType.Leave,
            "DAY_OFF" => ScheduleEntryType.DayOff,
            _ => throw new BadRequestException("Loại mục lịch không hợp lệ.")
        };
        ShiftType? shiftType = null;
        if (entryType == ScheduleEntryType.Shift)
        {
            shiftType = input.ShiftType?.Trim().ToUpperInvariant() switch
            {
                "MORNING" => ShiftType.Morning,
                "AFTERNOON" => ShiftType.Afternoon,
                "NIGHT" => ShiftType.Night,
                _ => throw new BadRequestException("Loại ca phải là MORNING, AFTERNOON hoặc NIGHT.")
            };
        }
        else if (!string.IsNullOrWhiteSpace(input.ShiftType))
            throw new BadRequestException("Khoảng nghỉ không có loại ca.");

        EnsureFuture(input.StartAt);
        var localStart = TimeZoneInfo.ConvertTime(input.StartAt, Vietnam);
        var localEnd = TimeZoneInfo.ConvertTime(input.EndAt, Vietnam);
        var startDate = DateOnly.FromDateTime(localStart.DateTime);
        var endDate = DateOnly.FromDateTime(localEnd.DateTime);
        if (startDate < schedule.PeriodStart || endDate > schedule.PeriodEnd)
            throw new BusinessRuleException("Ca hoặc khoảng nghỉ phải nằm trọn trong kỳ lịch.");
        if (entryType == ScheduleEntryType.Shift)
        {
            ValidateShift(shiftType!.Value, localStart, localEnd);
            if (await db.WorkScheduleEntries.AnyAsync(e => e.WorkScheduleId == schedule.Id
                && e.DriverId == input.DriverId && e.EntryType == ScheduleEntryType.Shift
                && e.ShiftType != shiftType && (!replacingId.HasValue || e.Id != replacingId.Value), ct))
                throw new BusinessRuleException("Mỗi tài xế chỉ được làm một loại ca trong cùng tuần.");
        }
        if (entryType == ScheduleEntryType.DayOff
            && (localStart.TimeOfDay != TimeSpan.Zero
                || localEnd.TimeOfDay.Ticks != TimeSpan.TicksPerDay - 10))
            throw new BusinessRuleException("Ngày nghỉ phải tính trọn ngày từ 00:00 đến hết ngày kết thúc.");

        var driver = await db.Drivers.AsNoTracking()
            .Include(d => d.Account)
            .Include(d => d.VehicleType)
            .SingleOrDefaultAsync(d => d.Id == input.DriverId, ct)
            ?? throw new NotFoundException("Không tìm thấy tài xế.");
        if (driver.EmploymentStatus == DriverEmploymentStatus.Terminated)
            throw new BusinessRuleException("Tài xế đã nghỉ việc không được phân vào lịch mới.");
        if (entryType == ScheduleEntryType.Shift
            && (driver.EmploymentStatus != DriverEmploymentStatus.Active
                || driver.Account.Status != AccountStatus.Active
                || driver.Account.Role != AccountRole.Driver))
            throw new BusinessRuleException("Chỉ tài xế đang làm việc và tài khoản đang hoạt động mới được phân ca.");
        if (entryType == ScheduleEntryType.Shift
            && !WorkScheduleShiftRules.IsShiftAllowedForVehicle(
                "SHIFT",
                shiftType!.Value.ToString(),
                driver.VehicleType?.Code,
                driver.VehicleType?.MaximumWeightKg))
        {
            throw new BusinessRuleException(
                WorkScheduleShiftRules.HeavyVehicleNightOnlyMessage(driver.FullName));
        }

        return new WorkScheduleEntry
        {
            WorkScheduleId = schedule.Id,
            DriverId = input.DriverId,
            EntryType = entryType,
            ShiftType = shiftType,
            StartAt = input.StartAt.ToUniversalTime(),
            EndAt = input.EndAt.ToUniversalTime(),
            Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim()
        };
    }

    private static void ValidateShift(ShiftType shift, DateTimeOffset start, DateTimeOffset end)
    {
        var startHour = shift switch { ShiftType.Morning => 6, ShiftType.Afternoon => 14, ShiftType.Night => 22, _ => -1 };
        var endHour = shift switch { ShiftType.Morning => 14, ShiftType.Afternoon => 22, ShiftType.Night => 6, _ => -1 };
        if (start.Hour != startHour || start.Minute != 0 || start.Second != 0
            || end.Hour != endHour || end.Minute != 0 || end.Second != 0
            || end - start != TimeSpan.FromHours(8))
            throw new BusinessRuleException("Ca phải đúng khung giờ sáng 06–14, chiều 14–22 hoặc tối 22–06.");
        if (start.DayOfWeek == DayOfWeek.Sunday || end.DayOfWeek == DayOfWeek.Sunday)
            throw new BusinessRuleException("Không xếp ca Chủ nhật hoặc ca tối thứ Bảy.");
    }

    private void EnsureFuture(DateTimeOffset start)
    {
        if (start <= clock.GetUtcNow())
            throw new BusinessRuleException("Không thể thêm hoặc sửa mục lịch đã bắt đầu.");
    }

    private void EnsureWeekNotStarted(DateOnly monday)
    {
        var start = new DateTimeOffset(monday.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        if (clock.GetUtcNow() >= start)
            throw new BusinessRuleException("Lịch phải được tạo và công bố trước khi tuần bắt đầu.");
    }

    private async Task EnsureHasShiftAsync(long scheduleId, CancellationToken ct)
    {
        if (!await db.WorkScheduleEntries.AsNoTracking().AnyAsync(
                e => e.WorkScheduleId == scheduleId && e.EntryType == ScheduleEntryType.Shift, ct))
            throw new BusinessRuleException("Lịch phải có ít nhất một ca với tài xế; không được để bản nháp rỗng.");
    }

    private static string? ValidateReason(WorkSchedule schedule, string? reason)
    {
        var value = reason?.Trim();
        if (ScheduleTextValidation.ReasonError(value, schedule.Status == WorkScheduleStatus.Published) is {} error)
            throw new BadRequestException(error);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private void AddAudit(long actorId, string action, long entityId, string description,
        string entityType = "WORK_SCHEDULE", string? reason = null) =>
        db.AuditLogs.Add(new AuditLog
        {
            ActorAccountId = actorId,
            ActorType = AuditActorType.Admin,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Description = description,
            Reason = reason,
            CreatedAt = clock.GetUtcNow()
        });

    private static Exception MapDatabaseError(PostgresException pg) => pg.SqlState switch
    {
        "23505" => new ConflictException("Tuần này đã có lịch hoặc mục lịch bị trùng. Hãy tải lại dữ liệu."),
        "P1282" => new BusinessRuleException("Lịch vẫn bao phủ chuyến đã phân công. Hãy xử lý chuyến trước khi sửa ca."),
        "P1143" or "P1144" or "P1145" or "P1146" or "P1147" or "P1142" =>
            new BusinessRuleException(pg.MessageText),
        "23514" => new BusinessRuleException("Dữ liệu lịch không thỏa ràng buộc của PostgreSQL."),
        _ => pg
    };
}
