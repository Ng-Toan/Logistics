using Logistics.Application.Reports;
using Logistics.Contracts.Reports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/reports")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class ReportsController(
    IReportReadService reportReadService,
    ReportExporterRegistry exporterRegistry) : ControllerBase
{
    [HttpGet("summary")]
    public Task<ReportSnapshot> Summary(
        [FromQuery] DateOnly fromDate,
        [FromQuery] DateOnly toDate,
        [FromQuery] string groupBy = ReportFilterConstants.GroupByDay,
        [FromQuery] string orderChannel = ReportFilterConstants.ChannelAll,
        [FromQuery] long? operationsDriverId = null,
        CancellationToken cancellationToken = default)
    {
        var query = new ReportQuery(fromDate, toDate, groupBy, orderChannel, operationsDriverId);
        return reportReadService.ReadSummaryAsync(query, cancellationToken);
    }

    [HttpGet("export")]
    public async Task<IActionResult> Export(
        [FromQuery] DateOnly fromDate,
        [FromQuery] DateOnly toDate,
        [FromQuery] string groupBy = ReportFilterConstants.GroupByDay,
        [FromQuery] string orderChannel = ReportFilterConstants.ChannelAll,
        [FromQuery] long? operationsDriverId = null,
        [FromQuery] string format = ReportFilterConstants.FormatExcel,
        CancellationToken cancellationToken = default)
    {
        var exporter = exporterRegistry.Resolve(format);
        var query = new ReportQuery(fromDate, toDate, groupBy, orderChannel, operationsDriverId);

        // Materialize snapshot and release the read-only DB transaction BEFORE rendering/exporting.
        var snapshot = await reportReadService.ReadSummaryAsync(query, cancellationToken);

        await using var buffer = new MemoryStream();
        await exporter.ExportAsync(snapshot, buffer, cancellationToken);
        var bytes = buffer.ToArray();

        var fileName = $"logistics-report-{snapshot.EffectiveQuery.FromDate:yyyyMMdd}-{snapshot.EffectiveQuery.ToDate:yyyyMMdd}.{exporter.FileExtension}";
        return File(bytes, exporter.ContentType, fileName);
    }
}
