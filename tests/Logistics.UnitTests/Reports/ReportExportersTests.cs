using System.Text;
using ClosedXML.Excel;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Reports;
using Logistics.Contracts.Reports;
using Logistics.Infrastructure.Reports.Exporters;
using PdfSharp.Pdf.IO;

namespace Logistics.UnitTests.Reports;

public sealed class ReportExportersTests
{
    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+CMD()", "'+CMD()")]
    [InlineData("-100", "'-100")]
    [InlineData("@SUM(A1:A2)", "'@SUM(A1:A2)")]
    [InlineData("  =HYPERLINK(\"http://x\")", "'  =HYPERLINK(\"http://x\")")]
    [InlineData("\t+1", "'\t+1")]
    [InlineData("\r\n-2", "'\r\n-2")]
    [InlineData("\0=3", "'\0=3")]
    [InlineData("Normal Text", "Normal Text")]
    public void SanitizeFormulaCell_NeutralizesDangerousPrefixesIncludingLeadingWhitespaceAndControls(
        string input,
        string expected)
    {
        Assert.Equal(expected, ReportCsvSanitizer.SanitizeFormulaCell(input));
    }

    [Fact]
    public async Task ExcelReportExporter_WritesFiveSheetsNumericCellsAndSanitizedText()
    {
        var exporter = new ExcelReportExporter();
        var snapshot = BuildSampleSnapshot(customerName: "  =CMD|' /C calc'!A0");

        await using var stream = new MemoryStream();
        await exporter.ExportAsync(snapshot, stream);
        stream.Position = 0;

        using var workbook = new XLWorkbook(stream);
        Assert.Equal(5, workbook.Worksheets.Count);
        Assert.Equal("TongQuan", workbook.Worksheet(1).Name);
        Assert.Equal("TheoThoiGian", workbook.Worksheet(2).Name);
        Assert.Equal("KhachHang", workbook.Worksheet(3).Name);
        Assert.Equal("TaiXe", workbook.Worksheet(4).Name);
        Assert.Equal("SuCo", workbook.Worksheet(5).Name);

        var summary = workbook.Worksheet("TongQuan");
        Assert.Equal(XLDataType.Number, summary.Cell(7, 2).DataType);
        Assert.Equal(15_000_000m, summary.Cell(7, 2).GetValue<decimal>());

        var customers = workbook.Worksheet("KhachHang");
        var sanitizedCell = customers.Cell(3, 2);
        Assert.Equal(XLDataType.Text, sanitizedCell.DataType);
        Assert.False(sanitizedCell.HasFormula);
        Assert.True(sanitizedCell.Style.IncludeQuotePrefix || sanitizedCell.GetString().StartsWith("'", StringComparison.Ordinal));
        Assert.Equal(XLDataType.Number, customers.Cell(3, 5).DataType);
    }

    [Fact]
    public async Task CsvReportExporter_EmitsUtf8BomRfc4180QuotesAndNeutralizesFormulas()
    {
        var exporter = new CsvReportExporter();
        var snapshot = BuildSampleSnapshot(customerName: "=SUM(A1), \"Quoted\" Co.");

        await using var stream = new MemoryStream();
        await exporter.ExportAsync(snapshot, stream);
        var bytes = stream.ToArray();

        Assert.True(bytes.Length > 3);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("\"'=SUM(A1), \"\"Quoted\"\" Co.\"", text, StringComparison.Ordinal);
        Assert.Contains("RECOGNIZED_REVENUE", text, StringComparison.Ordinal);

        // Negative numeric financial values must stay un-prefixed so spreadsheets parse them as numbers.
        var negativeSnapshot = snapshot with
        {
            RevenueLessDriverPayrollVnd = -500_000m,
            RevenueLessDriverPayrollUnavailableReason = null
        };
        await using var negStream = new MemoryStream();
        await exporter.ExportAsync(negativeSnapshot, negStream);
        var negText = Encoding.UTF8.GetString(negStream.ToArray(), 3, (int)negStream.Length - 3);
        Assert.Contains(",-500000,", negText, StringComparison.Ordinal);
        Assert.DoesNotContain("'-500000", negText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PdfReportExporter_RendersVietnamesePdfAndHandlesEmptySnapshot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var exporter = new PdfReportExporter();
        await using var stream = new MemoryStream();
        await exporter.ExportAsync(BuildSampleSnapshot("Công ty Vận tải Đắc Lợi — TP.HCM"), stream);
        var bytes = stream.ToArray();

        Assert.Equal((byte)'%', bytes[0]);
        Assert.Equal((byte)'P', bytes[1]);
        Assert.Equal((byte)'D', bytes[2]);
        Assert.Equal((byte)'F', bytes[3]);

        stream.Position = 0;
        using var parsed = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        Assert.True(parsed.PageCount >= 1);

        // Empty snapshot renders cleanly without exceptions.
        await using var emptyStream = new MemoryStream();
        await exporter.ExportAsync(BuildEmptySnapshot(), emptyStream);
        emptyStream.Position = 0;
        using var emptyParsed = PdfReader.Open(emptyStream, PdfDocumentOpenMode.Import);
        Assert.True(emptyParsed.PageCount >= 1);
    }

    [Fact]
    public void ReportExporterRegistry_ResolvesRegisteredFormatsAndRejectsUnknown()
    {
        var registry = new ReportExporterRegistry(
            [new ExcelReportExporter(), new CsvReportExporter(), new PdfReportExporter()]);

        Assert.IsType<ExcelReportExporter>(registry.Resolve("xlsx"));
        Assert.IsType<ExcelReportExporter>(registry.Resolve("excel"));
        Assert.IsType<CsvReportExporter>(registry.Resolve("CSV"));
        Assert.IsType<PdfReportExporter>(registry.Resolve("pdf"));
        Assert.Throws<BadRequestException>(() => registry.Resolve("docx"));
    }

    private static ReportSnapshot BuildSampleSnapshot(string customerName) =>
        new(
            GeneratedAtUtc: new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero),
            EffectiveQuery: new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)),
            RecognizedRevenue: new ReportRecognizedRevenue(15_000_000m, true, 5, [], []),
            CashCollected: new ReportCashCollected(
                12_000_000m,
                9_000_000m,
                3_000_000m,
                0m,
                4,
                [new ReportAmountBucket("DEPOSIT", "Tiền cọc", 4_000_000m, 2)],
                [new ReportAmountBucket("VNPAY_SANDBOX", "VNPay (Sandbox)", 12_000_000m, 4)],
                []),
            Payroll: new ReportPayrollSummary(
                5_000_000m,
                5_000_000m,
                4_500_000m,
                500_000m,
                [new DateOnly(2026, 12, 1)],
                1,
                0,
                0,
                1,
                0,
                0,
                true,
                ReportFilterConstants.PayrollBasisNote),
            RevenueLessDriverPayrollVnd: 10_000_000m,
            RevenueLessDriverPayrollUnavailableReason: null,
            RevenueAndCashSeries:
            [
                new ReportPeriodPoint(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 1), "01/12", 2, 6_000_000m, 5_000_000m),
                new ReportPeriodPoint(new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 2), "02/12", 3, 9_000_000m, 7_000_000m)
            ],
            DeliverySla: new ReportDeliverySla(ReportFilterConstants.SlaCohortLabel, 4, 1, 5, 0, 0, 80.0m),
            TripCohort: new ReportTripCohort(
                ReportFilterConstants.TripCohortLabel,
                5,
                1,
                [new ReportStatusCount("COMPLETED", "Hoàn thành", 4)]),
            IncidentCohort: new ReportIncidentCohort(
                ReportFilterConstants.IncidentCohortLabel,
                1,
                0,
                [new ReportStatusCount("TRAFFIC", "Ùn tắc giao thông", 1)],
                [new ReportStatusCount("RESOLVED", "Đã giải quyết", 1)],
                [new ReportStatusCount("CAN_CONTINUE", "Có thể tiếp tục", 1)]),
            TopCustomers:
            [
                new ReportCustomerRow(1, "KH-01", customerName, "STANDARD", 5, 15_000_000m, 12_000_000m, 5, 4, 80.0m)
            ],
            DriverOperations:
            [
                new ReportDriverOperationsRow(1, "TX-01", "Nguyễn Văn Tài", 4, 4, 0, 0, 0, 1, 0)
            ],
            CompanyHeader: new ReportCompanyHeader("CÔNG TY LOGISTICS HCM", "451 Lê Văn Việt", "0909000111", "ops@example.com", "0312345678"));

    private static ReportSnapshot BuildEmptySnapshot() =>
        new(
            GeneratedAtUtc: new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero),
            EffectiveQuery: new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 7)),
            RecognizedRevenue: new ReportRecognizedRevenue(0m, true, 0, [], []),
            CashCollected: new ReportCashCollected(0m, 0m, 0m, 0m, 0, [], [], []),
            Payroll: new ReportPayrollSummary(null, 0m, 0m, 0m, [new DateOnly(2026, 12, 1)], 0, 0, 0, 0, 0, 0, false, ReportFilterConstants.PayrollBasisNote),
            RevenueLessDriverPayrollVnd: null,
            RevenueLessDriverPayrollUnavailableReason: "Chưa trọn tháng.",
            RevenueAndCashSeries: [],
            DeliverySla: new ReportDeliverySla(ReportFilterConstants.SlaCohortLabel, 0, 0, 0, 0, 0, null),
            TripCohort: new ReportTripCohort(ReportFilterConstants.TripCohortLabel, 0, 0, []),
            IncidentCohort: new ReportIncidentCohort(ReportFilterConstants.IncidentCohortLabel, 0, 0, [], [], []),
            TopCustomers: [],
            DriverOperations: [],
            CompanyHeader: new ReportCompanyHeader("CÔNG TY LOGISTICS", null, null, null, null));
}
