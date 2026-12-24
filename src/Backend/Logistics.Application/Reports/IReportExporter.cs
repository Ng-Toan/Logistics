using Logistics.Contracts.Reports;

namespace Logistics.Application.Reports;

public interface IReportExporter
{
    string Format { get; }
    string ContentType { get; }
    string FileExtension { get; }

    Task ExportAsync(
        ReportSnapshot snapshot,
        Stream output,
        CancellationToken cancellationToken = default);
}
