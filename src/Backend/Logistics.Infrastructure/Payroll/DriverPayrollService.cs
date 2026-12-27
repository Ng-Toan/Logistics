using System.Text.Json;
using Logistics.Infrastructure.Quotations;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Payroll;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Staff;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Payroll;

public sealed class DriverPayrollService(LogisticsDbContext db, TimeProvider clock)
{
    private static readonly TimeSpan Vietnam = TimeSpan.FromHours(7);
    private sealed record StoredStatement(long Id, decimal StandardHours, string Status, string Snapshot, long Version);
    private sealed record DriverStoredStatement(long DriverId, long Id, decimal StandardHours, string Status, string Snapshot, long Version);
    private sealed record DriverStoredSalaryRate(long DriverId, DateOnly EffectiveMonth, decimal MonthlyVnd, decimal NightPremiumRate);
    private sealed record StoredAttendance(long EntryId, DateOnly WorkDate, long ScheduleVersion, long Version,
        DateTimeOffset? WorkStart, DateTimeOffset? WorkEnd, DateTimeOffset? PaidLeaveStart,
        DateTimeOffset? PaidLeaveEnd, string? Reason);
    private sealed record Candidate(long EntryId, long ScheduleVersion, DateOnly Day, DateOnly Week,
        string Kind, string? Shift, DateTimeOffset From, DateTimeOffset To);
    private sealed record Snapshot(PayrollAmounts? Amounts, PayrollAttendanceRow[] Attendance);
    private sealed record MonthData(Driver Driver, DateOnly Month, DriverSalaryRate[] Rates, StoredStatement? Statement,
        PayrollAttendanceRow[] Rows, bool HasUnpublishedWeeks);
    private DateTimeOffset Now => clock.GetUtcNow();
    private DateOnly Today => LocalDate(Now);
    private static DateOnly LocalDate(DateTimeOffset date) => DateOnly.FromDateTime(date.ToOffset(Vietnam).DateTime);
    private static DateTimeOffset Midnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), Vietnam);
    private static DateOnly Week(DateOnly date) => date.AddDays(-((int)date.DayOfWeek + 6) % 7);
    private static DateOnly First(DateOnly date) => new(date.Year, date.Month, 1);

    public async Task<IReadOnlyList<DriverPayrollRow>> ListAsync(DateOnly month, CancellationToken ct)
    {
        await using var snapshot = await RequestFulfillmentService.ReadSnapshotAsync(db, ct);
        ValidateMonth(month);
        var monthEnd = month.AddMonths(1);
        var end = monthEnd.AddDays(-1);
        var drivers = await db.Drivers.AsNoTracking()
            .Where(d => (d.HiredAt == null || d.HiredAt <= end)
                && (d.TerminatedAt == null || d.TerminatedAt >= month))
            .OrderBy(d => d.FullName)
            .ThenBy(d => d.Id)
            .ToArrayAsync(ct);
        if (drivers.Length == 0)
        {
            return [];
        }

        var driverIds = drivers.Select(d => d.Id).ToArray();
        var statementsByDriverId = (await db.Database.SqlQuery<DriverStoredStatement>($"""
            SELECT driver_id AS "DriverId", statement_id AS "Id", standard_hours AS "StandardHours",
                   status AS "Status", snapshot::text AS "Snapshot", version AS "Version"
            FROM public.driver_payroll_statements
            WHERE month_start={month} AND driver_id=ANY({driverIds})
            """).ToArrayAsync(ct))
            .ToDictionary(
                s => s.DriverId,
                s => new StoredStatement(s.Id, s.StandardHours, s.Status, s.Snapshot, s.Version));

        var nonFinalDrivers = drivers
            .Where(d => !statementsByDriverId.TryGetValue(d.Id, out var st) || st.Status == "DRAFT")
            .ToArray();

        var draftDriverIds = nonFinalDrivers
            .Where(d => statementsByDriverId.TryGetValue(d.Id, out var st) && st.Status == "DRAFT")
            .Select(d => d.Id)
            .ToArray();
        var ratesByDriverId = draftDriverIds.Length == 0
            ? Enumerable.Empty<DriverStoredSalaryRate>().ToLookup(r => r.DriverId, r => new DriverSalaryRate(r.EffectiveMonth, r.MonthlyVnd, r.NightPremiumRate))
            : (await db.Database.SqlQuery<DriverStoredSalaryRate>($"""
                SELECT driver_id AS "DriverId", effective_month AS "EffectiveMonth",
                       monthly_vnd AS "MonthlyVnd", night_premium_rate AS "NightPremiumRate"
                FROM public.driver_salary_rates
                WHERE driver_id=ANY({draftDriverIds})
                ORDER BY driver_id, effective_month DESC
                """).ToArrayAsync(ct))
                .ToLookup(r => r.DriverId, r => new DriverSalaryRate(r.EffectiveMonth, r.MonthlyVnd, r.NightPremiumRate));

        var activeWindows = nonFinalDrivers
            .Select(driver =>
            {
                var effectiveStart = driver.HiredAt is { } hired && hired > month ? hired : month;
                var effectiveEnd = driver.TerminatedAt is { } endDate && endDate < monthEnd ? endDate.AddDays(1) : monthEnd;
                return (Driver: driver, Start: effectiveStart, End: effectiveEnd);
            })
            .Where(w => w.End > w.Start)
            .ToArray();

        var candidatesByDriverId = new Dictionary<long, Candidate[]>();
        var attendanceByKey = new Dictionary<(long EntryId, DateOnly WorkDate), StoredAttendance>();
        if (activeWindows.Length > 0)
        {
            var activeDriverIds = activeWindows.Select(w => w.Driver.Id).ToArray();
            var monthStartUtc = Midnight(month).ToUniversalTime();
            var monthEndUtc = Midnight(monthEnd).ToUniversalTime();
            var entriesByDriverId = (await db.WorkScheduleEntries.AsNoTracking()
                .Include(e => e.WorkSchedule)
                .Where(e => activeDriverIds.Contains(e.DriverId)
                    && e.WorkSchedule.Status == WorkScheduleStatus.Published
                    && e.StartAt < monthEndUtc
                    && e.EndAt > monthStartUtc)
                .OrderBy(e => e.StartAt)
                .ToArrayAsync(ct))
                .ToLookup(e => e.DriverId);

            foreach (var window in activeWindows)
            {
                var fromUtc = Midnight(window.Start).ToUniversalTime();
                var toUtc = Midnight(window.End).ToUniversalTime();
                var expanded = entriesByDriverId[window.Driver.Id]
                    .Where(e => e.StartAt < toUtc && e.EndAt > fromUtc)
                    .SelectMany(entry => Expand(entry, window.Start, window.End))
                    .ToArray();
                candidatesByDriverId[window.Driver.Id] = expanded;
            }

            var allEntryIds = candidatesByDriverId.Values
                .SelectMany(list => list)
                .Select(c => c.EntryId)
                .Distinct()
                .ToArray();
            if (allEntryIds.Length > 0)
            {
                attendanceByKey = (await db.Database.SqlQuery<StoredAttendance>($"""
                    SELECT schedule_entry_id AS "EntryId", work_date AS "WorkDate", schedule_version AS "ScheduleVersion",
                           version AS "Version", work_start AS "WorkStart", work_end AS "WorkEnd",
                           paid_leave_start AS "PaidLeaveStart", paid_leave_end AS "PaidLeaveEnd", reason AS "Reason"
                    FROM public.driver_attendance
                    WHERE schedule_entry_id=ANY({allEntryIds})
                    """).ToArrayAsync(ct))
                    .ToDictionary(r => (r.EntryId, r.WorkDate));
            }
        }

        var now = Now;
        List<DriverPayrollRow> rows = new(drivers.Length);
        foreach (var driver in drivers)
        {
            var statement = statementsByDriverId.GetValueOrDefault(driver.Id);
            MonthData data;
            if (statement is { Status: not "DRAFT" })
            {
                data = new MonthData(driver, month, [], statement, [], false);
            }
            else
            {
                var rates = statement?.Status == "DRAFT"
                    ? ratesByDriverId[driver.Id].ToArray()
                    : [];
                var attendanceRows = candidatesByDriverId.TryGetValue(driver.Id, out var candidates)
                    ? BuildAttendanceRows(candidates, attendanceByKey, null, now)
                    : [];
                data = new MonthData(driver, month, rates, statement, attendanceRows, false);
            }

            rows.Add(Header(data, ShowAmounts(data)));
        }

        return rows;
    }

    public async Task<DriverPayrollDetail> DetailAsync(long driverId, DateOnly month, CancellationToken ct)
    {
        await using var snapshot = await RequestFulfillmentService.ReadSnapshotAsync(db, ct);
        var data = await ReadMonthAsync(driverId, month, ct);
        var amounts = ShowAmounts(data);
        var displayed = data.Statement is { Status: not "DRAFT" } statement
            ? Decode(statement).Attendance.Select(row => row with { CanEdit = false }).ToArray() : data.Rows;
        var supplements = data.Statement is { } saved
            ? await db.Database.SqlQuery<PayrollSupplement>($"""
                SELECT supplement_id AS "Id", amount_vnd AS "AmountVnd", reason AS "Reason", recorded_at AS "RecordedAt"
                FROM public.driver_payroll_supplements WHERE statement_id={saved.Id} ORDER BY supplement_id
                """).ToArrayAsync(ct) : [];
        var entireMonth = (data.Driver.HiredAt is null || data.Driver.HiredAt.Value <= month)
            && (data.Driver.TerminatedAt is null || data.Driver.TerminatedAt.Value >= month.AddMonths(1).AddDays(-1));
        var suggested = entireMonth && data.Rows.All(r => r.Kind == "Shift") ? Math.Round(data.Rows
            .Sum(r => Hours(r.From, r.To, Midnight(month), Midnight(month.AddMonths(1)))), 2) : 0;
        return new(Header(data, amounts), month, data.Driver.HiredAt, data.Driver.TerminatedAt, data.Rates,
            displayed, amounts, supplements, data.HasUnpublishedWeeks, suggested)
            { CalculationBasis = Basis(data) };
    }

    public async Task<MyDriverPayrollResponse> GetMyPayrollAsync(long driverAccountId, DateOnly? month, CancellationToken ct)
    {
        if (month.HasValue)
        {
            ValidateMonth(month.Value);
        }

        await using var snapshot = await RequestFulfillmentService.ReadSnapshotAsync(db, ct);
        var driver = await db.Drivers.AsNoTracking()
            .SingleOrDefaultAsync(d => d.AccountId == driverAccountId, ct)
            ?? throw new NotFoundException("Không tìm thấy hồ sơ tài xế.");

        var availableMonths = await db.Database.SqlQuery<DateOnly>($"""
            SELECT month_start AS "Value"
            FROM public.driver_payroll_statements
            WHERE driver_id={driver.Id} AND status IN ('APPROVED','PAID')
            ORDER BY month_start DESC
            """).ToArrayAsync(ct);

        var targetMonth = month ?? (availableMonths.Length > 0 ? availableMonths[0] : First(Today));
        ValidateMonth(targetMonth);

        var statements = await db.Database.SqlQuery<StoredStatement>($"""
            SELECT statement_id AS "Id", standard_hours AS "StandardHours", status AS "Status",
                   snapshot::text AS "Snapshot", version AS "Version"
            FROM public.driver_payroll_statements
            WHERE driver_id={driver.Id} AND month_start={targetMonth} AND status IN ('APPROVED','PAID')
            """).ToArrayAsync(ct);

        var statement = statements.SingleOrDefault();
        if (statement is null)
        {
            return new MyDriverPayrollResponse(
                targetMonth,
                IsFinalized: false,
                Status: "NOT_FINALIZED",
                StandardHours: null,
                ConfirmedCount: 0,
                AttendanceCount: 0,
                Amounts: null,
                Supplements: [],
                SupplementTotalVnd: 0m,
                CombinedTotalVnd: null,
                AvailableMonths: availableMonths);
        }

        var decoded = Decode(statement);
        var supplements = await db.Database.SqlQuery<PayrollSupplement>($"""
            SELECT supplement_id AS "Id", amount_vnd AS "AmountVnd", reason AS "Reason", recorded_at AS "RecordedAt"
            FROM public.driver_payroll_supplements
            WHERE statement_id={statement.Id}
            ORDER BY supplement_id
            """).ToArrayAsync(ct);

        var supplementTotal = supplements.Sum(s => s.AmountVnd);
        var combinedTotal = decoded.Amounts is null ? (decimal?)null : decoded.Amounts.GrossVnd + supplementTotal;
        return new MyDriverPayrollResponse(
            targetMonth,
            IsFinalized: true,
            Status: statement.Status,
            StandardHours: statement.StandardHours,
            ConfirmedCount: decoded.Attendance.Count(r => r.Confirmed),
            AttendanceCount: decoded.Attendance.Length,
            Amounts: decoded.Amounts,
            Supplements: supplements,
            SupplementTotalVnd: supplementTotal,
            CombinedTotalVnd: combinedTotal,
            AvailableMonths: availableMonths);
    }

    public async Task<DriverPayrollDetail> SetSalaryAsync(long driverId, DateOnly month, SaveDriverSalaryRate input,
        long actor, CancellationToken ct)
    {
        ValidateMonth(input.EffectiveMonth);
        if (!QuotationMoney.IsWholeVnd(input.MonthlyVnd) || input.MonthlyVnd <= 0)
            throw new BadRequestException("Lương tháng phải là số nguyên VND lớn hơn 0.");
        if (input.NightPremiumRate is < 0.30m or > 10m || decimal.Round(input.NightPremiumRate, 4) != input.NightPremiumRate)
            throw new BadRequestException("Tỷ lệ cộng làm đêm phải từ 30% và tối đa hai số lẻ khi nhập phần trăm.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockDriverAsync(driverId, ct);
        var data = await ReadMonthAsync(driverId, month, ct);
        if (data.Rates.Length > 0 && input.EffectiveMonth < First(Today).AddMonths(1))
            throw new BadRequestException("Điều chỉnh lương có hiệu lực sớm nhất từ ngày đầu tháng sau.");
        if (data.Rates.Any(r => r.EffectiveMonth == input.EffectiveMonth))
            throw new ConflictException("Tài xế đã có mức lương cho tháng hiệu lực này.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.driver_salary_rates(driver_id, effective_month, monthly_vnd, night_premium_rate, created_by)
            VALUES ({driverId}, {input.EffectiveMonth}, {input.MonthlyVnd}, {input.NightPremiumRate}, {actor})
            """, ct);
        await TouchDraftsAsync(driverId, input.EffectiveMonth, null, ct);
        await AuditAsync(driverId, actor, "DRIVER_SALARY_SET", new { input.EffectiveMonth, input.MonthlyVnd, input.NightPremiumRate }, null, ct);
        await tx.CommitAsync(ct);
        return await DetailAsync(driverId, month, ct);
    }

    public async Task<DriverPayrollDetail> SaveAttendanceAsync(long driverId, DateOnly month, SavePayrollAttendance input,
        long actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockDriverAsync(driverId, ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM public.work_schedule_entries WHERE work_schedule_entry_id={input.EntryId} AND driver_id={driverId} FOR SHARE", ct);
        var data = await ReadMonthAsync(driverId, month, ct);
        var row = data.Rows.SingleOrDefault(r => r.EntryId == input.EntryId && r.WorkDate == input.WorkDate)
            ?? throw new NotFoundException("Không tìm thấy ca trong kỳ này.");
        if (row.ScheduleVersion != input.ScheduleVersion || row.Version != input.Version)
            throw new ConflictException("Ca hoặc công đã thay đổi. Hãy tải lại.");
        if (!row.CanEdit) throw new ConflictException("Ca chưa kết thúc hoặc có phần giờ thuộc phiếu lương đã chốt.");
        await SaveAttendanceCoreAsync(row, input.WorkStart, input.WorkEnd, input.PaidLeaveStart, input.PaidLeaveEnd,
            input.Reason, actor, ct);
        await TouchDraftsAsync(driverId, First(LocalDate(row.From)), LastMonth(row.To), ct);
        await AuditAsync(driverId, actor, "DRIVER_ATTENDANCE_CONFIRMED", new { input.EntryId, input.WorkDate }, input.Reason?.Trim(), ct);
        await tx.CommitAsync(ct);
        return await DetailAsync(driverId, month, ct);
    }

    public async Task<DriverPayrollDetail> ConfirmWeekAsync(long driverId, DateOnly month, DateOnly week, long actor,
        CancellationToken ct)
    {
        if (week.DayOfWeek != DayOfWeek.Monday) throw new BadRequestException("Chọn ngày thứ Hai của tuần.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockDriverAsync(driverId, ct);
        var data = await ReadMonthAsync(driverId, month, ct);
        var candidates = data.Rows.Where(r => r.WeekStart == week && r.Kind == "Shift" && !r.Confirmed && r.CanEdit).ToArray();
        if (candidates.Length == 0) throw new BadRequestException("Tuần này chưa có ca làm đã kết thúc để xác nhận theo lịch.");
        foreach (var row in candidates)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM public.work_schedule_entries WHERE work_schedule_entry_id={row.EntryId} FOR SHARE", ct);
            await SaveAttendanceCoreAsync(row, row.From, row.To, null, null, null, actor, ct);
        }
        await TouchDraftsAsync(driverId, First(LocalDate(candidates.Min(c => c.From))), LastMonth(candidates.Max(c => c.To)), ct);
        await AuditAsync(driverId, actor, "DRIVER_ATTENDANCE_WEEK_CONFIRMED", new { week, count = candidates.Length }, null, ct);
        await tx.CommitAsync(ct);
        return await DetailAsync(driverId, month, ct);
    }

    public async Task<DriverPayrollDetail> SaveDraftAsync(long driverId, DateOnly month, SavePayrollDraft input,
        long actor, CancellationToken ct)
    {
        if (input.StandardHours is < 1 or > 744 || decimal.Round(input.StandardHours, 2) != input.StandardHours)
            throw new BadRequestException("Nhập giờ công chuẩn của cả kỳ, từ 1 đến 744 giờ và tối đa 2 số lẻ.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockDriverAsync(driverId, ct);
        var data = await ReadMonthAsync(driverId, month, ct);
        if (data.Statement is { Status: not "DRAFT" } || data.Statement?.Version != input.Version)
            throw new ConflictException("Phiếu lương đã thay đổi. Hãy tải lại.");
        var amounts = Calculate(data, input.StandardHours);
        var snapshot = JsonSerializer.Serialize(new Snapshot(amounts, data.Rows));
        if (data.Statement is null)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO public.driver_payroll_statements(driver_id, month_start, standard_hours, status, snapshot)
                VALUES ({driverId}, {month}, {input.StandardHours}, 'DRAFT', CAST({snapshot} AS jsonb))
                """, ct);
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.driver_payroll_statements SET standard_hours={input.StandardHours},
                    snapshot=CAST({snapshot} AS jsonb), version=version+1 WHERE statement_id={data.Statement.Id}
                """, ct);
        await AuditAsync(driverId, actor, "DRIVER_PAYROLL_DRAFT_SAVED", new { month, input.StandardHours }, null, ct);
        await tx.CommitAsync(ct);
        return await DetailAsync(driverId, month, ct);
    }

    public async Task<DriverPayrollDetail> ChangeStateAsync(long driverId, DateOnly month, PayrollVersionCommand input,
        string target, long actor, CancellationToken ct)
    {
        try { return await ChangeStateCoreAsync(driverId, month, input, target, actor, ct); }
        catch (Exception error) when (QuotationCommandRunner.IsConcurrencyFailure(error))
        { throw new ConflictException("Căn cứ lương đang được cập nhật đồng thời. Hãy tải lại và xem số tiền mới trước khi xác nhận."); }
    }
    private async Task<DriverPayrollDetail> ChangeStateCoreAsync(long driverId, DateOnly month, PayrollVersionCommand input,
        string target, long actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", ct);
        await LockDriverAsync(driverId, ct);
        if (target == "APPROVED")
            await db.Database.ExecuteSqlRawAsync("LOCK TABLE public.work_schedules, public.work_schedule_entries, public.driver_salary_rates, public.driver_attendance IN SHARE MODE", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.driver_payroll_statements WHERE driver_id={driverId} AND month_start={month} FOR UPDATE", ct);
        // A short SHARE lock freezes all calculation sources, including new rows/weeks.
        // Concurrent approvals may read these sources; ordinary writers wait until commit.
        var data = await ReadMonthAsync(driverId, month, ct);
        var statement = data.Statement ?? throw new NotFoundException("Cần lập bảng lương nháp trước.");
        if (statement.Version != input.Version) throw new ConflictException("Phiếu lương đã thay đổi. Hãy tải lại.");
        var reason = input.Reason?.Trim();
        var now = Now;
        if (target == "APPROVED" && statement.Status == "DRAFT")
        {
            if (string.IsNullOrWhiteSpace(input.CalculationBasis) || input.CalculationBasis != Basis(data))
                throw new ConflictException("Căn cứ tính lương đã thay đổi. Hãy tải lại và xem số tiền mới trước khi xác nhận chốt.");
            if (data.Driver.HiredAt is null)
                throw new BadRequestException("Cần xác nhận ngày vào làm trong hồ sơ tài xế trước khi chốt lương.");
            if (Today < month.AddMonths(1) || data.HasUnpublishedWeeks || data.Rows.Length == 0 || data.Rows.Any(r => !r.Confirmed))
                throw new BadRequestException("Chỉ chốt sau khi kết thúc tháng và có đủ lịch đã công bố, công đã xác nhận.");
            var amounts = Calculate(data, statement.StandardHours)
                ?? throw new BadRequestException("Chưa có mức lương hiệu lực hoặc giờ hưởng lương vượt giờ chuẩn.");
            var snapshot = JsonSerializer.Serialize(new Snapshot(amounts, data.Rows));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.driver_payroll_statements SET status='APPROVED', approved_at={now},
                    snapshot=CAST({snapshot} AS jsonb), version=version+1 WHERE statement_id={statement.Id}
                """, ct);
        }
        else if (target == "DRAFT" && statement.Status == "APPROVED")
        {
            if (reason is null || reason.Length is < 1 or > 500)
                throw new BadRequestException("Nhập lý do mở lại, tối đa 500 ký tự.");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.driver_payroll_statements SET status='DRAFT', approved_at=NULL, version=version+1
                WHERE statement_id={statement.Id}
                """, ct);
        }
        else if (target == "PAID" && statement.Status == "APPROVED")
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public.driver_payroll_statements SET status='PAID', paid_at={now}, version=version+1
                WHERE statement_id={statement.Id}
                """, ct);
        }
        else throw new ConflictException("Trạng thái phiếu lương không cho phép thao tác này.");
        await AuditAsync(statement.Id, actor, "DRIVER_PAYROLL_" + target, new { month, driverId }, reason, ct);
        await tx.CommitAsync(ct);
        return await DetailAsync(driverId, month, ct);
    }

    public async Task<DriverPayrollDetail> SupplementAsync(long driverId, DateOnly month, AddPayrollSupplement input,
        long actor, CancellationToken ct)
    {
        var reason = input.Reason?.Trim() ?? "";
        if (!QuotationMoney.IsWholeVnd(input.AmountVnd) || input.AmountVnd <= 0 || reason.Length is < 1 or > 500
            || input.OperationId == Guid.Empty)
            throw new BadRequestException("Nhập số tiền bổ sung lớn hơn 0 và lý do tối đa 500 ký tự.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockDriverAsync(driverId, ct);
        var statement = (await ReadMonthAsync(driverId, month, ct)).Statement;
        if (statement is not { Status: "PAID" }) throw new ConflictException("Chỉ ghi trả bổ sung cho phiếu đã trả.");
        var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.driver_payroll_supplements(statement_id, amount_vnd, reason, operation_id, recorded_by)
            VALUES ({statement.Id}, {input.AmountVnd}, {reason}, {input.OperationId}, {actor})
            ON CONFLICT(operation_id) DO NOTHING
            """, ct);
        if (count == 0 && !await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM public.driver_payroll_supplements WHERE operation_id={input.OperationId}
                AND statement_id={statement.Id} AND amount_vnd={input.AmountVnd} AND reason={reason} AND recorded_by={actor}
            """).AnyAsync(ct))
            throw new ConflictException("Mã thao tác đã dùng cho khoản bổ sung khác.");
        if (count != 0)
            await AuditAsync(statement.Id, actor, "DRIVER_PAYROLL_SUPPLEMENT_RECORDED", new { input.AmountVnd }, reason, ct);
        await tx.CommitAsync(ct);
        return await DetailAsync(driverId, month, ct);
    }

    private async Task<MonthData> ReadMonthAsync(long driverId, DateOnly month, CancellationToken ct, Driver? known = null)
    {
        ValidateMonth(month);
        var driver = known ?? await db.Drivers.AsNoTracking().SingleOrDefaultAsync(d => d.Id == driverId, ct)
            ?? throw new NotFoundException("Không tìm thấy tài xế.");
        var end = month.AddMonths(1);
        var effectiveStart = driver.HiredAt is { } hired && hired > month ? hired : month;
        var effectiveEnd = driver.TerminatedAt is { } endDate && endDate < end ? endDate.AddDays(1) : end;
        var rates = await db.Database.SqlQuery<DriverSalaryRate>($"""
            SELECT effective_month AS "EffectiveMonth", monthly_vnd AS "MonthlyVnd", night_premium_rate AS "NightPremiumRate" FROM public.driver_salary_rates
            WHERE driver_id={driverId} ORDER BY effective_month DESC
            """).ToArrayAsync(ct);
        var statements = await db.Database.SqlQuery<StoredStatement>($"""
            SELECT statement_id AS "Id", standard_hours AS "StandardHours", status AS "Status",
                   snapshot::text AS "Snapshot", version AS "Version"
            FROM public.driver_payroll_statements WHERE driver_id={driverId} AND month_start={month}
            """).ToArrayAsync(ct);
        var statement = statements.SingleOrDefault();
        if (effectiveEnd <= effectiveStart) return new(driver, month, rates, statement, [], false);
        var from = Midnight(effectiveStart).ToUniversalTime();
        var to = Midnight(effectiveEnd).ToUniversalTime();
        var entries = await db.WorkScheduleEntries.AsNoTracking().Include(e => e.WorkSchedule)
            .Where(e => e.DriverId == driverId && e.WorkSchedule.Status == WorkScheduleStatus.Published
                && e.StartAt < to && e.EndAt > from).OrderBy(e => e.StartAt).ToArrayAsync(ct);
        var weeks = await db.WorkSchedules.AsNoTracking().Where(s => s.Status == WorkScheduleStatus.Published
                && s.PeriodStart >= Week(effectiveStart) && s.PeriodStart < effectiveEnd)
            .Select(s => s.PeriodStart).ToArrayAsync(ct);
        var missingWeeks = false;
        for (var week = Week(effectiveStart); week < effectiveEnd; week = week.AddDays(7))
            if (!weeks.Contains(week)) missingWeeks = true;

        var candidates = entries.SelectMany(entry => Expand(entry, effectiveStart, effectiveEnd)).ToArray();
        var ids = candidates.Select(r => r.EntryId).Distinct().ToArray();
        var confirmations = ids.Length == 0 ? [] : await db.Database.SqlQuery<StoredAttendance>($"""
            SELECT schedule_entry_id AS "EntryId", work_date AS "WorkDate", schedule_version AS "ScheduleVersion",
                   version AS "Version", work_start AS "WorkStart", work_end AS "WorkEnd",
                   paid_leave_start AS "PaidLeaveStart", paid_leave_end AS "PaidLeaveEnd", reason AS "Reason"
            FROM public.driver_attendance WHERE schedule_entry_id=ANY({ids})
            """).ToArrayAsync(ct);
        var byKey = confirmations.ToDictionary(r => (r.EntryId, r.WorkDate));
        var protectedMonths = await db.Database.SqlQuery<DateOnly>($"""
            SELECT month_start AS "Value" FROM public.driver_payroll_statements
            WHERE driver_id={driverId} AND status IN ('APPROVED','PAID')
              AND month_start BETWEEN {month.AddMonths(-1)} AND {month.AddMonths(1)}
            """).ToArrayAsync(ct);
        var rows = BuildAttendanceRows(candidates, byKey, protectedMonths, Now);
        return new(driver, month, rates, statement, rows, missingWeeks);
    }

    private static PayrollAttendanceRow[] BuildAttendanceRows(
        Candidate[] candidates,
        Dictionary<(long EntryId, DateOnly WorkDate), StoredAttendance> byKey,
        DateOnly[]? protectedMonths,
        DateTimeOffset now)
    {
        return candidates.Select(c =>
        {
            var saved = byKey.GetValueOrDefault((c.EntryId, c.Day));
            var confirmed = saved is not null && saved.ScheduleVersion == c.ScheduleVersion;
            var canEdit = protectedMonths is not null
                && c.To <= now
                && !protectedMonths.Any(m => c.From < Midnight(m.AddMonths(1)) && c.To > Midnight(m));
            return new PayrollAttendanceRow(
                c.EntryId,
                c.ScheduleVersion,
                saved?.Version,
                c.Day,
                c.Week,
                c.Kind,
                c.Shift,
                c.From,
                c.To,
                confirmed,
                confirmed ? saved?.WorkStart : null,
                confirmed ? saved?.WorkEnd : null,
                confirmed ? saved?.PaidLeaveStart : null,
                confirmed ? saved?.PaidLeaveEnd : null,
                confirmed ? saved?.Reason : null,
                canEdit);
        }).OrderBy(r => r.From).ThenBy(r => r.EntryId).ToArray();
    }

    private static IEnumerable<Candidate> Expand(WorkScheduleEntry entry, DateOnly start, DateOnly end)
    {
        var from = entry.StartAt.ToOffset(Vietnam);
        var to = entry.EndAt.ToOffset(Vietnam);
        if (entry.EntryType == ScheduleEntryType.Shift)
        {
            yield return new(entry.Id, entry.RowVersion, LocalDate(from), entry.WorkSchedule.PeriodStart,
                "Shift", entry.ShiftType?.ToString(), from, to);
            yield break;
        }
        var first = LocalDate(from) < start ? start : LocalDate(from);
        for (var day = first; day < end && Midnight(day) < to; day = day.AddDays(1))
        {
            var a = from > Midnight(day) ? from : Midnight(day);
            var b = to < Midnight(day.AddDays(1)) ? to : Midnight(day.AddDays(1));
            if (a < b)
                yield return new(entry.Id, entry.RowVersion, day, entry.WorkSchedule.PeriodStart,
                    entry.EntryType.ToString(), null, a, b);
        }
    }

    private async Task SaveAttendanceCoreAsync(PayrollAttendanceRow row, DateTimeOffset? workStart,
        DateTimeOffset? workEnd, DateTimeOffset? leaveStart, DateTimeOffset? leaveEnd, string? reason,
        long actor, CancellationToken ct)
    {
        var note = reason?.Trim();
        var hasException = workStart != row.From || workEnd != row.To || leaveStart.HasValue;
        if (note?.Length > 500 || (hasException && string.IsNullOrEmpty(note)))
            throw new BadRequestException("Thay đổi công so với ca cần lý do, tối đa 500 ký tự.");
        CheckInterval(workStart, workEnd, row);
        CheckInterval(leaveStart, leaveEnd, row);
        if (workStart.HasValue && (row.Kind != "Shift" || leaveStart < workEnd && workStart < leaveEnd))
            throw new BadRequestException("Giờ làm và giờ nghỉ có lương phải tách riêng và giờ làm phải thuộc ca.");
        var start = workStart?.ToUniversalTime();
        var end = workEnd?.ToUniversalTime();
        var paidStart = leaveStart?.ToUniversalTime();
        var paidEnd = leaveEnd?.ToUniversalTime();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.driver_attendance(schedule_entry_id, work_date, schedule_version, work_start, work_end,
                paid_leave_start, paid_leave_end, reason, confirmed_by, confirmed_at)
            VALUES ({row.EntryId}, {row.WorkDate}, {row.ScheduleVersion}, {start}, {end},
                {paidStart}, {paidEnd}, {note}, {actor}, {Now})
            ON CONFLICT(schedule_entry_id, work_date) DO UPDATE SET schedule_version=EXCLUDED.schedule_version,
                work_start=EXCLUDED.work_start, work_end=EXCLUDED.work_end, paid_leave_start=EXCLUDED.paid_leave_start,
                paid_leave_end=EXCLUDED.paid_leave_end, reason=EXCLUDED.reason, confirmed_by=EXCLUDED.confirmed_by,
                confirmed_at=EXCLUDED.confirmed_at, version=driver_attendance.version+1
            """, ct);
    }

    private static void CheckInterval(DateTimeOffset? start, DateTimeOffset? end, PayrollAttendanceRow row)
    {
        if (start.HasValue != end.HasValue || (start.HasValue &&
            (start < row.From || end > row.To || end <= start || end - start > TimeSpan.FromHours(8))))
            throw new BadRequestException("Khoảng giờ xác nhận phải nằm trong mục lịch, tối đa 8 giờ.");
    }

    private static string Basis(MonthData data) => QuotationCommandRunner.PayloadHash(new
    {
        DriverId = data.Driver.Id, data.Month, data.Driver.HiredAt, data.Driver.TerminatedAt,
        StandardHours = data.Statement?.StandardHours, StatementVersion = data.Statement?.Version,
        Rate = data.Rates.FirstOrDefault(r => r.EffectiveMonth <= data.Month), data.HasUnpublishedWeeks,
        Rows = data.Rows.Select(r => new { r.EntryId, r.ScheduleVersion, r.Version, r.WorkDate, r.WeekStart,
            r.Kind, r.Shift, r.From, r.To, r.Confirmed, r.WorkStart, r.WorkEnd, r.PaidLeaveStart, r.PaidLeaveEnd, r.Reason })
    });

    private static PayrollAmounts? ShowAmounts(MonthData data) => data.Statement switch
    {
        { Status: "DRAFT" } draft => Calculate(data, draft.StandardHours),
        { } final => Decode(final).Amounts,
        _ => null
    };

    private static PayrollAmounts? Calculate(MonthData data, decimal standard)
    {
        var rate = data.Rates.FirstOrDefault(r => r.EffectiveMonth <= data.Month);
        if (rate is null) return null;
        var a = Midnight(data.Month);
        var b = Midnight(data.Month.AddMonths(1));
        if (data.Driver.HiredAt is { } hired && Midnight(hired) > a) a = Midnight(hired);
        if (data.Driver.TerminatedAt is { } ended && Midnight(ended.AddDays(1)) < b) b = Midnight(ended.AddDays(1));
        var confirmed = data.Rows.Where(r => r.Confirmed).ToArray();
        var work = confirmed.Sum(r => Hours(r.WorkStart, r.WorkEnd, a, b));
        var paid = confirmed.Sum(r => Hours(r.PaidLeaveStart, r.PaidLeaveEnd, a, b));
        var night = confirmed.Where(r => r.Shift == "Night").Sum(r => Hours(r.WorkStart, r.WorkEnd, a, b));
        if (work + paid > standard) return null;
        var hourly = rate.MonthlyVnd / standard;
        var basic = QuotationMoney.LineAmount(work + paid, hourly);
        var nightPay = QuotationMoney.LineAmount(night, hourly * rate.NightPremiumRate);
        if (!QuotationMoney.IsWholeVnd(basic + nightPay)) throw new BadRequestException("Tổng tiền lương vượt giới hạn.");
        return new(rate.MonthlyVnd, standard, work, paid, night, hourly, rate.NightPremiumRate, basic, nightPay, basic + nightPay);
    }

    private static decimal Hours(DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset a, DateTimeOffset b)
    {
        if (from is not { } start || to is not { } end) return 0;
        if (start < a) start = a;
        if (end > b) end = b;
        return start < end ? (end - start).Ticks / (decimal)TimeSpan.TicksPerHour : 0;
    }

    private static Snapshot Decode(StoredStatement statement) =>
        JsonSerializer.Deserialize<Snapshot>(statement.Snapshot) ?? throw new InvalidOperationException("Phiếu lương thiếu dữ liệu.");

    private static DriverPayrollRow Header(MonthData data, PayrollAmounts? amounts)
    {
        var statement = data.Statement;
        var rows = statement is { Status: not "DRAFT" } ? Decode(statement).Attendance : data.Rows;
        return new(data.Driver.Id, data.Driver.DriverCode, data.Driver.FullName, statement?.Id, statement?.Version,
            statement?.Status ?? "NEW", statement?.StandardHours, rows.Count(r => r.Confirmed), rows.Length,
            amounts?.BaseVnd, amounts?.NightVnd, amounts?.GrossVnd);
    }

    private async Task LockDriverAsync(long driver, CancellationToken ct)
    {
        var rows = await db.Drivers.FromSqlInterpolated($"SELECT * FROM public.drivers WHERE driver_id={driver} FOR UPDATE")
            .AsNoTracking().ToListAsync(ct);
        if (rows.Count == 0) throw new NotFoundException("Không tìm thấy tài xế.");
    }

    private async Task AuditAsync(long id, long actor, string action, object values, string? reason, CancellationToken ct)
    {
        StaffScope.Audit(db, null, Now, "DRIVER_PAYROLL", id, action, values, reason, actor);
        await db.SaveChangesAsync(ct);
    }

    private static DateOnly LastMonth(DateTimeOffset end) => First(LocalDate(end.AddTicks(-1)));

    private async Task TouchDraftsAsync(long driver, DateOnly first, DateOnly? last, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.driver_payroll_statements SET version=version+1
            WHERE driver_id={driver} AND status='DRAFT' AND month_start>={first}
               AND month_start<=COALESCE(CAST({last} AS date), DATE '2100-12-01')
            """, ct);
    }

    private static void ValidateMonth(DateOnly month)
    {
        if (month.Day != 1 || month.Year is < 2000 or > 2100)
            throw new BadRequestException("Chọn tháng hợp lệ (ngày đầu tháng).");
    }
}
