using System.Globalization;
using System.Text;
using Logistics.Application.Reports;
using Logistics.Contracts.Reports;

namespace Logistics.Infrastructure.Reports.Exporters;

public sealed class CsvReportExporter : IReportExporter
{
    public string Format => ReportFilterConstants.FormatCsv;
    public string ContentType => "text/csv; charset=utf-8";
    public string FileExtension => "csv";

    public async Task ExportAsync(
        ReportSnapshot snapshot,
        Stream output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(output);

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await using var writer = new StreamWriter(output, utf8Bom, bufferSize: 16384, leaveOpen: true)
        {
            NewLine = "\r\n"
        };

        await WriteRowAsync(writer,
        [
            Text("Section"), Text("Key"), Text("Label"),
            Text("CountOrOrders"), Text("AmountOrPrimaryVnd"), Text("SecondaryVndOrRate"), Text("Note")
        ], cancellationToken);

        await WriteRowAsync(writer,
        [
            Text("META"),
            Text("PERIOD"),
            Text($"{snapshot.EffectiveQuery.FromDate:yyyy-MM-dd}..{snapshot.EffectiveQuery.ToDate:yyyy-MM-dd}"),
            Text(""),
            Text(""),
            Text(""),
            Text($"GroupBy={snapshot.EffectiveQuery.GroupBy};Channel={snapshot.EffectiveQuery.OrderChannel};Driver={snapshot.EffectiveQuery.OperationsDriverId?.ToString(CultureInfo.InvariantCulture) ?? "ALL"}")
        ], cancellationToken);

        await WriteRowAsync(writer,
        [
            Text("KPI"),
            Text("RECOGNIZED_REVENUE"),
            Text("Doanh thu ghi nhận"),
            Num(snapshot.RecognizedRevenue.EligibleRequestCount),
            Num(snapshot.RecognizedRevenue.KnownAmountVnd),
            Text(""),
            Text(snapshot.RecognizedRevenue.IsComplete ? "COMPLETE" : "INCOMPLETE")
        ], cancellationToken);

        await WriteRowAsync(writer,
        [
            Text("KPI"),
            Text("CASH_COLLECTED"),
            Text("Thực thu trong kỳ"),
            Num(snapshot.CashCollected.TransactionCount),
            Num(snapshot.CashCollected.TotalVnd),
            Text(""),
            Text($"Standard={MoneyText(snapshot.CashCollected.StandardVnd)};Regular={MoneyText(snapshot.CashCollected.RegularVnd)};Unattributed={MoneyText(snapshot.CashCollected.UnattributedVnd)}")
        ], cancellationToken);

        await WriteRowAsync(writer,
        [
            Text("KPI"),
            Text("PAYROLL"),
            Text("Lương tài xế chốt"),
            Num(snapshot.Payroll.ApprovedCount + snapshot.Payroll.PaidCount),
            snapshot.Payroll.FinalizedTotalVnd.HasValue ? Num(snapshot.Payroll.FinalizedTotalVnd.Value) : Text(""),
            Num(snapshot.Payroll.FinalizedKnownAmountVnd),
            Text(snapshot.Payroll.BasisNote)
        ], cancellationToken);

        await WriteRowAsync(writer,
        [
            Text("KPI"),
            Text("REVENUE_LESS_PAYROLL"),
            Text("Doanh thu trừ lương tài xế"),
            Text(""),
            snapshot.RevenueLessDriverPayrollVnd.HasValue ? Num(snapshot.RevenueLessDriverPayrollVnd.Value) : Text(""),
            Text(""),
            Text(snapshot.RevenueLessDriverPayrollUnavailableReason ?? "OK")
        ], cancellationToken);

        await WriteRowAsync(writer,
        [
            Text("KPI"),
            Text("DELIVERY_SLA"),
            Text("Tỷ lệ giao đúng hạn (SLA)"),
            Num(snapshot.DeliverySla.EvaluatedCount),
            Num(snapshot.DeliverySla.OnTimeCount),
            snapshot.DeliverySla.OnTimePercentage.HasValue ? Num(snapshot.DeliverySla.OnTimePercentage.Value, "0.0") : Text(""),
            Text(snapshot.DeliverySla.CohortLabel)
        ], cancellationToken);

        foreach (var point in snapshot.RevenueAndCashSeries)
        {
            await WriteRowAsync(writer,
            [
                Text("SERIES"),
                Text($"{point.BucketStart:yyyy-MM-dd}"),
                Text(point.Label),
                Num(point.CompletedRequestCount),
                Num(point.RecognizedRevenueVnd),
                Num(point.CashCollectedVnd),
                Text($"{point.BucketStart:yyyy-MM-dd}..{point.BucketEnd:yyyy-MM-dd}")
            ], cancellationToken);
        }

        foreach (var customer in snapshot.TopCustomers)
        {
            await WriteRowAsync(writer,
            [
                Text("CUSTOMER"),
                Text(customer.CustomerCode),
                Text(customer.CustomerName),
                Num(customer.CompletedRequestCount),
                Num(customer.RecognizedRevenueVnd),
                Num(customer.CashCollectedVnd),
                Text($"{customer.OrderChannel}; {snapshot.TopCustomersCohortNote}")
            ], cancellationToken);
        }

        foreach (var driver in snapshot.DriverOperations)
        {
            await WriteRowAsync(writer,
            [
                Text("DRIVER"),
                Text(driver.DriverCode),
                Text(driver.DriverName),
                Num(driver.TotalTrips),
                Num(driver.CompletedTrips),
                Num(driver.IncidentCount),
                Text($"Failed={driver.FailedTrips};Cancelled={driver.CancelledTrips};CannotContinue={driver.CannotContinueIncidentCount}")
            ], cancellationToken);
        }

        foreach (var item in snapshot.TripCohort.ByCurrentStatus)
        {
            await WriteRowAsync(writer,
            [
                Text("TRIP_STATUS"),
                Text(item.Key),
                Text(item.Label),
                Num(item.Count),
                Text(""),
                Text(""),
                Text(snapshot.TripCohort.CohortLabel)
            ], cancellationToken);
        }

        foreach (var item in snapshot.IncidentCohort.ByContinuationStatus)
        {
            await WriteRowAsync(writer,
            [
                Text("INCIDENT_CONT"),
                Text(item.Key),
                Text(item.Label),
                Num(item.Count),
                Text(""),
                Text(""),
                Text(snapshot.IncidentCohort.CohortLabel)
            ], cancellationToken);
        }

        foreach (var issue in snapshot.RecognizedRevenue.PeriodExclusions)
        {
            await WriteRowAsync(writer,
            [
                Text("EXCLUSION_PERIOD"),
                Num(issue.RootRequestId),
                Text(issue.Reason),
                Text(""),
                Text(""),
                Text(""),
                Text(issue.OperationsFinishedAt?.ToString("O") ?? "")
            ], cancellationToken);
        }

        foreach (var issue in snapshot.RecognizedRevenue.UnattributedFinanceIssues)
        {
            await WriteRowAsync(writer,
            [
                Text("EXCLUSION_UNDATED"),
                Num(issue.RootRequestId),
                Text(issue.Reason),
                Text(""),
                Text(""),
                Text(""),
                Text("")
            ], cancellationToken);
        }

        await writer.FlushAsync(cancellationToken);
    }

    private readonly record struct CsvCell(string Value, bool IsTrustedNumeric);

    private static CsvCell Text(string? value) => new(value ?? string.Empty, false);

    private static CsvCell Num(int value) => new(value.ToString(CultureInfo.InvariantCulture), true);

    private static CsvCell Num(long value) => new(value.ToString(CultureInfo.InvariantCulture), true);

    private static CsvCell Num(decimal value, string format = "0.##") =>
        new(value.ToString(format, CultureInfo.InvariantCulture), true);

    private static string MoneyText(decimal value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static Task WriteRowAsync(StreamWriter writer, CsvCell[] cells, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var line = string.Join(",", cells.Select(cell =>
            cell.IsTrustedNumeric
                ? cell.Value
                : ReportCsvSanitizer.EscapeCsvField(cell.Value)));
        return writer.WriteLineAsync(line.AsMemory(), ct);
    }
}
