namespace Logistics.Application.Reports;

public sealed class ReportExporterRegistry
{
    private readonly Dictionary<string, IReportExporter> _exporters;

    public ReportExporterRegistry(IEnumerable<IReportExporter> exporters)
    {
        ArgumentNullException.ThrowIfNull(exporters);
        _exporters = exporters.ToDictionary(
            e => ReportFilterValidator.NormalizeExportFormat(e.Format),
            StringComparer.Ordinal);
    }

    public IReportExporter Resolve(string format)
    {
        var normalized = ReportFilterValidator.NormalizeExportFormat(format);
        if (!_exporters.TryGetValue(normalized, out var exporter))
        {
            throw new Common.Exceptions.BadRequestException(
                $"Chưa đăng ký bộ xuất báo cáo cho định dạng {normalized}.");
        }

        return exporter;
    }
}
