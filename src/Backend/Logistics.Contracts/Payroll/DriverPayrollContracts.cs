namespace Logistics.Contracts.Payroll;

public sealed record DriverSalaryRate(DateOnly EffectiveMonth, decimal MonthlyVnd, decimal NightPremiumRate);
public sealed record SaveDriverSalaryRate(DateOnly EffectiveMonth, decimal MonthlyVnd, decimal NightPremiumRate = 0.30m);

public sealed record DriverPayrollRow(long DriverId, string DriverCode, string DriverName, long? StatementId,
    long? StatementVersion, string Status, decimal? StandardHours, int Confirmed, int AttendanceCount,
    decimal? BaseVnd, decimal? NightVnd, decimal? GrossVnd);

public sealed record PayrollAttendanceRow(long EntryId, long ScheduleVersion, long? Version, DateOnly WorkDate,
    DateOnly WeekStart, string Kind, string? Shift, DateTimeOffset From, DateTimeOffset To, bool Confirmed,
    DateTimeOffset? WorkStart, DateTimeOffset? WorkEnd, DateTimeOffset? PaidLeaveStart, DateTimeOffset? PaidLeaveEnd,
    string? Reason, bool CanEdit);

public sealed record SavePayrollAttendance(long EntryId, DateOnly WorkDate, long ScheduleVersion, long? Version,
    DateTimeOffset? WorkStart, DateTimeOffset? WorkEnd, DateTimeOffset? PaidLeaveStart, DateTimeOffset? PaidLeaveEnd,
    string? Reason);

public sealed record ConfirmPayrollWeek(DateOnly WeekStart);
public sealed record SavePayrollDraft(decimal StandardHours, long? Version);
public sealed record PayrollVersionCommand(long Version, string? Reason, string? CalculationBasis = null);
public sealed record AddPayrollSupplement(decimal AmountVnd, string Reason, Guid OperationId);

public sealed record PayrollAmounts(decimal MonthlyVnd, decimal StandardHours, decimal WorkedHours,
    decimal PaidLeaveHours, decimal NightHours, decimal HourlyVnd, decimal NightPremiumRate, decimal BaseVnd,
    decimal NightVnd, decimal GrossVnd);
public sealed record PayrollSupplement(long Id, decimal AmountVnd, string Reason, DateTimeOffset RecordedAt);
public sealed record DriverPayrollDetail(DriverPayrollRow Header, DateOnly Month, DateOnly? HiredAt,
    DateOnly? TerminatedAt, IReadOnlyList<DriverSalaryRate> SalaryRates, IReadOnlyList<PayrollAttendanceRow> Attendance,
    PayrollAmounts? Amounts, IReadOnlyList<PayrollSupplement> Supplements, bool HasUnpublishedWeeks,
    decimal SuggestedStandardHours)
{
    public string CalculationBasis { get; init; } = "";
}

public sealed record MyDriverPayrollResponse(
    DateOnly Month,
    bool IsFinalized,
    string Status,
    decimal? StandardHours,
    int ConfirmedCount,
    int AttendanceCount,
    PayrollAmounts? Amounts,
    IReadOnlyList<PayrollSupplement> Supplements,
    decimal SupplementTotalVnd,
    decimal? CombinedTotalVnd,
    IReadOnlyList<DateOnly> AvailableMonths);
