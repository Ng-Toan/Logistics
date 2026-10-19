using Logistics.Contracts.Schedules;

namespace Logistics.Admin.Wpf.Services;

public interface IWorkScheduleApiClient
{
    Task<WorkScheduleWeekResponse> GetWeekAsync(
        DateOnly date,
        CancellationToken cancellationToken = default);

    Task<WorkScheduleWeekResponse> CreateAsync(CreateWorkScheduleRequest request, CancellationToken cancellationToken = default);
    Task<WorkScheduleWeekResponse> AddEntryAsync(long scheduleId, AddWorkScheduleEntryRequest request, CancellationToken cancellationToken = default);
    Task<WorkScheduleWeekResponse> UpdateEntryAsync(long scheduleId, long entryId, UpdateWorkScheduleEntryRequest request, CancellationToken cancellationToken = default);
    Task<WorkScheduleWeekResponse> DeleteEntryAsync(long scheduleId, long entryId, DeleteWorkScheduleEntryRequest request, CancellationToken cancellationToken = default);
    Task<WorkScheduleWeekResponse> PublishAsync(long scheduleId, long rowVersion, CancellationToken cancellationToken = default);
    Task<CreateScheduleDayOffResponse> CreateDayOffAsync(CreateScheduleDayOffRequest request, CancellationToken cancellationToken = default);
}
