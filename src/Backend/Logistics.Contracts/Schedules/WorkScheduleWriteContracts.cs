using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Schedules;

public sealed record WorkScheduleEntryInput(
    long DriverId,
    string EntryType,
    string? ShiftType,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    string? Note);

public sealed record CreateWorkScheduleRequest(
    DateOnly WeekStart,
    IReadOnlyList<WorkScheduleEntryInput> Entries);

public sealed record UpdateWorkScheduleEntryRequest(
    long RowVersion,
    WorkScheduleEntryInput Entry,
    string? Reason = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext context) => ScheduleTextValidation.ReasonResults(Reason);
}

public sealed record AddWorkScheduleEntryRequest(
    WorkScheduleEntryInput Entry,
    string? Reason = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext context) => ScheduleTextValidation.ReasonResults(Reason);
}

public sealed record DeleteWorkScheduleEntryRequest(
    long RowVersion,
    string? Reason = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext context) => ScheduleTextValidation.ReasonResults(Reason);
}

public sealed record CreateScheduleDayOffRequest(
    DateOnly StartDate,
    DateOnly EndDate,
    long? DriverId,
    bool AllDrivers,
    string HolidayName,
    string? Reason = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (ScheduleTextValidation.HolidayNameError(HolidayName) is {} message)
            yield return new ValidationResult(message, [nameof(HolidayName)]);
        foreach (var result in ScheduleTextValidation.ReasonResults(Reason)) yield return result;
    }
}

public sealed record CreateScheduleDayOffResponse(
    int CreatedEntries,
    IReadOnlyList<DateOnly> WeekStarts);

public sealed record PublishWorkScheduleRequest(long RowVersion);
