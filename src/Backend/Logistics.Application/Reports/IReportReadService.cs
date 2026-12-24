using Logistics.Contracts.Reports;

namespace Logistics.Application.Reports;

public interface IReportReadService
{
    Task<ReportSnapshot> ReadSummaryAsync(ReportQuery query, CancellationToken cancellationToken = default);
}
