using Logistics.Contracts.Dashboard;

namespace Logistics.Application.Dashboard;

public interface IDashboardReadService
{
    Task<DashboardOperationsResponse> ReadAsync(CancellationToken cancellationToken = default);
}
