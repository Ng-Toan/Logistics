using Logistics.Contracts.Schedules;

namespace Logistics.Admin.Wpf.Services;

public interface IWorkScheduleApiClient
{
    Task<WorkScheduleWeekResponse> GetWeekAsync(
        DateOnly date,
        CancellationToken cancellationToken = default);
}
