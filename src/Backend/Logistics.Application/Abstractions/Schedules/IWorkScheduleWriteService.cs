using Logistics.Contracts.Schedules;

namespace Logistics.Application.Abstractions.Schedules;

public interface IWorkScheduleWriteService
{
    Task<WorkScheduleWeekResponse> CreateAsync(CreateWorkScheduleRequest request, long adminAccountId, CancellationToken cancellationToken = default);
    Task<WorkScheduleWeekResponse> AddEntryAsync(long scheduleId, AddWorkScheduleEntryRequest request, long adminAccountId, CancellationToken cancellationToken = default);
    Task<WorkScheduleWeekResponse> UpdateEntryAsync(long scheduleId, long entryId, UpdateWorkScheduleEntryRequest request, long adminAccountId, CancellationToken cancellationToken = default);
    Task<WorkScheduleWeekResponse> DeleteEntryAsync(long scheduleId, long entryId, DeleteWorkScheduleEntryRequest request, long adminAccountId, CancellationToken cancellationToken = default);
    Task<CreateScheduleDayOffResponse> CreateDayOffAsync(CreateScheduleDayOffRequest request, long adminAccountId, CancellationToken cancellationToken = default);
    Task<WorkScheduleWeekResponse> PublishAsync(long scheduleId, PublishWorkScheduleRequest request, long adminAccountId, CancellationToken cancellationToken = default);
}
