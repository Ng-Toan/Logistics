using Logistics.Contracts.Schedules;

namespace Logistics.Application.Abstractions.Schedules;

public interface IWorkScheduleReadService
{
    Task<WorkScheduleWeekResponse> GetWeekAsync(
        DateOnly date,
        CancellationToken cancellationToken = default);

    Task<WorkScheduleWeekResponse> GetMyPublishedWeekAsync(
        long driverAccountId,
        DateOnly date,
        CancellationToken cancellationToken = default);
}
