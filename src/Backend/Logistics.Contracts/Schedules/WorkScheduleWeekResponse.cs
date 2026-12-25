namespace Logistics.Contracts.Schedules;

public sealed record WorkScheduleWeekResponse(
    DateOnly WeekStart,
    DateOnly WeekEnd,
    WorkScheduleHeaderResponse? Schedule,
    IReadOnlyList<WorkScheduleEntryResponse> Entries);

public sealed record WorkScheduleHeaderResponse(
    long Id,
    string ScheduleCode,
    string Status,
    DateTimeOffset? PublishedAt,
    long RowVersion);

public sealed record WorkScheduleEntryResponse(
    long Id,
    long DriverId,
    string DriverCode,
    string DriverName,
    string EntryType,
    string? ShiftType,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    string? Note,
    long RowVersion)
{
    public string? VehicleTypeCode { get; init; }
    public string? VehicleTypeName { get; init; }
    public decimal? VehicleTypeMaxWeightKg { get; init; }
}
