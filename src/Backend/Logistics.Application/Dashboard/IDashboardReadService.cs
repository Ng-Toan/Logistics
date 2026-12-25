using Logistics.Contracts.Dashboard;

namespace Logistics.Application.Dashboard;

public interface IDashboardReadService
{
    Task<DashboardOperationsResponse> ReadAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(7, cancellationToken);

    Task<DashboardOperationsResponse> ReadAsync(int trendDays, CancellationToken cancellationToken = default);
}
