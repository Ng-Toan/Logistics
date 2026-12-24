using ClosedXML.Excel;
using Logistics.Application.Reports;
using Logistics.Contracts.Reports;

namespace Logistics.Infrastructure.Reports.Exporters;

public sealed class ExcelReportExporter : IReportExporter
{
    public string Format => ReportFilterConstants.FormatExcel;
    public string ContentType => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public string FileExtension => "xlsx";

    public Task ExportAsync(
        ReportSnapshot snapshot,
        Stream output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        using var workbook = new XLWorkbook();

        BuildSummarySheet(workbook.Worksheets.Add("TongQuan"), snapshot);
        BuildSeriesSheet(workbook.Worksheets.Add("TheoThoiGian"), snapshot);
        BuildCustomersSheet(workbook.Worksheets.Add("KhachHang"), snapshot);
        BuildDriversSheet(workbook.Worksheets.Add("TaiXe"), snapshot);
        BuildIncidentsSheet(workbook.Worksheets.Add("SuCo"), snapshot);

        workbook.SaveAs(output);
        return Task.CompletedTask;
    }

    private static void BuildSummarySheet(IXLWorksheet ws, ReportSnapshot snapshot)
    {
        var row = 1;
        ws.Cell(row, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(snapshot.CompanyHeader.CompanyName);
        ws.Cell(row, 1).Style.Font.Bold = true;
        ws.Cell(row, 1).Style.Font.FontSize = 14;
        row++;

        ws.Cell(row++, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(
            $"Báo cáo & Thống kê ({snapshot.EffectiveQuery.FromDate:dd/MM/yyyy} - {snapshot.EffectiveQuery.ToDate:dd/MM/yyyy})");
        ws.Cell(row++, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(
            $"Nhóm: {FormatGroupBy(snapshot.EffectiveQuery.GroupBy)} | Kênh đơn: {FormatChannel(snapshot.EffectiveQuery.OrderChannel)} | "
            + $"Lọc tài xế (vận hành): {(snapshot.EffectiveQuery.OperationsDriverId?.ToString() ?? "Tất cả")}");
        ws.Cell(row++, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(
            $"Xuất lúc (UTC): {snapshot.GeneratedAtUtc:yyyy-MM-dd HH:mm:ss}");
        row++;

        ws.Cell(row, 1).Value = "Chỉ tiêu";
        ws.Cell(row, 2).Value = "Giá trị";
        ws.Cell(row, 3).Value = "Ghi chú / Phạm vi";
        StyleHeader(ws.Range(row, 1, row, 3));
        row++;

        WriteMoneyRow(ws, row++, "Doanh thu ghi nhận (đã đủ căn cứ)", snapshot.RecognizedRevenue.KnownAmountVnd,
            snapshot.RecognizedRevenue.IsComplete ? "Đầy đủ" : "Chưa đầy đủ (có mục loại trừ / thiếu kỳ)");
        WriteIntRow(ws, row++, "Số đơn hoàn tất hợp lệ", snapshot.RecognizedRevenue.EligibleRequestCount, FormatChannel(snapshot.EffectiveQuery.OrderChannel));
        WriteMoneyRow(ws, row++, "Thực thu trong kỳ (VND)", snapshot.CashCollected.TotalVnd,
            $"{snapshot.CashCollected.TransactionCount} giao dịch");
        WriteMoneyRow(ws, row++, "  - Thực thu Hợp đồng thường", snapshot.CashCollected.StandardVnd, "Hợp đồng thường");
        WriteMoneyRow(ws, row++, "  - Thực thu Khách quen", snapshot.CashCollected.RegularVnd, "Khách quen");
        WriteMoneyRow(ws, row++, "  - Thực thu chưa gán kênh", snapshot.CashCollected.UnattributedVnd,
            $"{snapshot.CashCollected.AttributionIssues.Count} mục");

        if (snapshot.Payroll.FinalizedTotalVnd is decimal payrollTotal)
        {
            WriteMoneyRow(ws, row++, "Lương tài xế chốt (VND)", payrollTotal, "Toàn công ty");
        }
        else
        {
            WriteMoneyRow(ws, row++, "Lương tài xế đã chốt (tạm tính biết được)", snapshot.Payroll.FinalizedKnownAmountVnd,
                "Chưa đầy đủ / có bản ghi chưa chốt hoặc lỗi");
        }

        if (snapshot.RevenueLessDriverPayrollVnd is decimal netDiff)
        {
            WriteMoneyRow(ws, row++, "Doanh thu trừ lương tài xế (VND)", netDiff, "Đủ điều kiện tính");
        }
        else
        {
            ws.Cell(row, 1).Value = "Doanh thu trừ lương tài xế (VND)";
            ws.Cell(row, 2).Value = "Không tính được";
            ws.Cell(row, 3).Value = ReportCsvSanitizer.SanitizeFormulaCell(
                snapshot.RevenueLessDriverPayrollUnavailableReason ?? string.Empty);
            row++;
        }

        if (snapshot.DeliverySla.OnTimePercentage is decimal slaPct)
        {
            ws.Cell(row, 1).Value = "Tỷ lệ giao đúng hạn";
            ws.Cell(row, 2).Value = slaPct;
            ws.Cell(row, 2).Style.NumberFormat.Format = "0.0\"%\"";
            ws.Cell(row, 3).Value = ReportCsvSanitizer.SanitizeFormulaCell(
                $"{snapshot.DeliverySla.OnTimeCount}/{snapshot.DeliverySla.EvaluatedCount} đạt chuẩn ({snapshot.DeliverySla.CohortLabel})");
            row++;
        }
        else
        {
            ws.Cell(row, 1).Value = "Tỷ lệ giao đúng hạn";
            ws.Cell(row, 2).Value = "Chưa có mẫu đánh giá";
            ws.Cell(row, 3).Value = ReportCsvSanitizer.SanitizeFormulaCell(snapshot.DeliverySla.CohortLabel);
            row++;
        }

        row++;
        ws.Cell(row++, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell($"Cơ sở tính lương: {snapshot.Payroll.BasisNote}");
        ws.Cell(row++, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(
            $"Tình trạng bảng lương: Đã chốt duyệt {snapshot.Payroll.ApprovedCount}, đã chi trả {snapshot.Payroll.PaidCount}, "
            + $"đang nháp {snapshot.Payroll.DraftCount}, chưa lập {snapshot.Payroll.MissingOrNewCount}, "
            + $"lỗi dữ liệu {snapshot.Payroll.InvalidStatementsCount}.");

        if (snapshot.RecognizedRevenue.PeriodExclusions.Count > 0 || snapshot.RecognizedRevenue.UnattributedFinanceIssues.Count > 0)
        {
            row++;
            ws.Cell(row, 1).Value = "Phân loại";
            ws.Cell(row, 2).Value = "Mã đơn gốc";
            ws.Cell(row, 3).Value = "Lý do";
            StyleHeader(ws.Range(row, 1, row, 3));
            row++;

            foreach (var item in snapshot.RecognizedRevenue.PeriodExclusions)
            {
                ws.Cell(row, 1).Value = "Loại trừ trong kỳ";
                ws.Cell(row, 2).Value = item.RootRequestId;
                ws.Cell(row, 3).Value = ReportCsvSanitizer.SanitizeFormulaCell(item.Reason);
                row++;
            }

            foreach (var item in snapshot.RecognizedRevenue.UnattributedFinanceIssues)
            {
                ws.Cell(row, 1).Value = "Không xác định kỳ";
                ws.Cell(row, 2).Value = item.RootRequestId;
                ws.Cell(row, 3).Value = ReportCsvSanitizer.SanitizeFormulaCell(item.Reason);
                row++;
            }
        }

        ws.Columns().AdjustToContents();
    }

    private static void BuildSeriesSheet(IXLWorksheet ws, ReportSnapshot snapshot)
    {
        var headers = new[] { "Kỳ", "Từ ngày", "Đến ngày", "Đơn hoàn tất", "Doanh thu ghi nhận (VND)", "Thực thu (VND)" };
        WriteHeaderRow(ws, 1, headers);

        var row = 2;
        foreach (var point in snapshot.RevenueAndCashSeries)
        {
            ws.Cell(row, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(point.Label);
            ws.Cell(row, 2).Value = point.BucketStart.ToString("yyyy-MM-dd");
            ws.Cell(row, 3).Value = point.BucketEnd.ToString("yyyy-MM-dd");
            ws.Cell(row, 4).Value = point.CompletedRequestCount;
            ws.Cell(row, 5).Value = point.RecognizedRevenueVnd;
            ws.Cell(row, 5).Style.NumberFormat.Format = "#,##0";
            ws.Cell(row, 6).Value = point.CashCollectedVnd;
            ws.Cell(row, 6).Style.NumberFormat.Format = "#,##0";
            row++;
        }

        ws.Columns().AdjustToContents();
    }

    private static void BuildCustomersSheet(IXLWorksheet ws, ReportSnapshot snapshot)
    {
        ws.Cell(1, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(snapshot.TopCustomersCohortNote);
        ws.Cell(1, 1).Style.Font.Italic = true;

        var headers = new[]
        {
            "Mã KH", "Tên khách hàng", "Kênh", "Đơn hoàn tất",
            "Doanh thu ghi nhận (VND)", "Thực thu trong kỳ (VND)", "Đơn đánh giá đúng hạn", "Đúng hạn", "Tỷ lệ (%)"
        };
        WriteHeaderRow(ws, 2, headers);

        var row = 3;
        foreach (var customer in snapshot.TopCustomers)
        {
            ws.Cell(row, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(customer.CustomerCode);
            ws.Cell(row, 2).Value = ReportCsvSanitizer.SanitizeFormulaCell(customer.CustomerName);
            ws.Cell(row, 3).Value = ReportCsvSanitizer.SanitizeFormulaCell(FormatChannel(customer.OrderChannel));
            ws.Cell(row, 4).Value = customer.CompletedRequestCount;
            ws.Cell(row, 5).Value = customer.RecognizedRevenueVnd;
            ws.Cell(row, 5).Style.NumberFormat.Format = "#,##0";
            ws.Cell(row, 6).Value = customer.CashCollectedVnd;
            ws.Cell(row, 6).Style.NumberFormat.Format = "#,##0";
            ws.Cell(row, 7).Value = customer.EvaluatedDeliveryCount;
            ws.Cell(row, 8).Value = customer.OnTimeDeliveryCount;
            if (customer.OnTimePercentage is decimal pct)
            {
                ws.Cell(row, 9).Value = pct;
                ws.Cell(row, 9).Style.NumberFormat.Format = "0.0";
            }
            row++;
        }

        ws.Columns().AdjustToContents();
    }

    private static void BuildDriversSheet(IXLWorksheet ws, ReportSnapshot snapshot)
    {
        ws.Cell(1, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(snapshot.TripCohort.CohortLabel);
        ws.Cell(1, 1).Style.Font.Italic = true;

        var headers = new[]
        {
            "Mã tài xế", "Tên tài xế", "Tổng chuyến", "Hoàn thành", "Thất bại", "Đã hủy",
            "Đang thực hiện / chờ", "Sự cố", "Sự cố không thể tiếp tục"
        };
        WriteHeaderRow(ws, 2, headers);

        var row = 3;
        foreach (var driver in snapshot.DriverOperations)
        {
            ws.Cell(row, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(driver.DriverCode);
            ws.Cell(row, 2).Value = ReportCsvSanitizer.SanitizeFormulaCell(driver.DriverName);
            ws.Cell(row, 3).Value = driver.TotalTrips;
            ws.Cell(row, 4).Value = driver.CompletedTrips;
            ws.Cell(row, 5).Value = driver.FailedTrips;
            ws.Cell(row, 6).Value = driver.CancelledTrips;
            ws.Cell(row, 7).Value = driver.ActiveOrPendingTrips;
            ws.Cell(row, 8).Value = driver.IncidentCount;
            ws.Cell(row, 9).Value = driver.CannotContinueIncidentCount;
            row++;
        }

        ws.Columns().AdjustToContents();
    }

    private static void BuildIncidentsSheet(IXLWorksheet ws, ReportSnapshot snapshot)
    {
        ws.Cell(1, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(snapshot.IncidentCohort.CohortLabel);
        ws.Cell(1, 1).Style.Font.Italic = true;

        var headers = new[] { "Phân nhóm", "Mã", "Nhãn", "Số lượng" };
        WriteHeaderRow(ws, 2, headers);

        var row = 3;
        foreach (var item in snapshot.TripCohort.ByCurrentStatus)
        {
            ws.Cell(row, 1).Value = "Chuyến theo trạng thái";
            ws.Cell(row, 2).Value = item.Key;
            ws.Cell(row, 3).Value = item.Label;
            ws.Cell(row, 4).Value = item.Count;
            row++;
        }

        foreach (var item in snapshot.IncidentCohort.ByType)
        {
            ws.Cell(row, 1).Value = "Sự cố theo loại";
            ws.Cell(row, 2).Value = item.Key;
            ws.Cell(row, 3).Value = item.Label;
            ws.Cell(row, 4).Value = item.Count;
            row++;
        }

        foreach (var item in snapshot.IncidentCohort.ByCurrentStatus)
        {
            ws.Cell(row, 1).Value = "Sự cố theo trạng thái";
            ws.Cell(row, 2).Value = item.Key;
            ws.Cell(row, 3).Value = item.Label;
            ws.Cell(row, 4).Value = item.Count;
            row++;
        }

        foreach (var item in snapshot.IncidentCohort.ByContinuationStatus)
        {
            ws.Cell(row, 1).Value = "Sự cố theo khả năng tiếp tục";
            ws.Cell(row, 2).Value = item.Key;
            ws.Cell(row, 3).Value = item.Label;
            ws.Cell(row, 4).Value = item.Count;
            row++;
        }

        ws.Columns().AdjustToContents();
    }

    private static void WriteHeaderRow(IXLWorksheet ws, int row, string[] headers)
    {
        for (var col = 0; col < headers.Length; col++)
        {
            ws.Cell(row, col + 1).Value = headers[col];
        }

        StyleHeader(ws.Range(row, 1, row, headers.Length));
    }

    private static void StyleHeader(IXLRange range)
    {
        range.Style.Font.Bold = true;
        range.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF3F9");
        range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        range.Style.Border.BottomBorderColor = XLColor.FromHtml("#CBD5E1");
    }

    private static void WriteMoneyRow(IXLWorksheet ws, int row, string label, decimal amount, string note)
    {
        ws.Cell(row, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(label);
        ws.Cell(row, 2).Value = amount;
        ws.Cell(row, 2).Style.NumberFormat.Format = "#,##0";
        ws.Cell(row, 3).Value = ReportCsvSanitizer.SanitizeFormulaCell(note);
    }

    private static void WriteIntRow(IXLWorksheet ws, int row, string label, int value, string note)
    {
        ws.Cell(row, 1).Value = ReportCsvSanitizer.SanitizeFormulaCell(label);
        ws.Cell(row, 2).Value = value;
        ws.Cell(row, 3).Value = ReportCsvSanitizer.SanitizeFormulaCell(note);
    }

    private static string FormatGroupBy(string groupBy) => groupBy switch
    {
        ReportFilterConstants.GroupByDay => "Theo ngày",
        ReportFilterConstants.GroupByWeek => "Theo tuần",
        ReportFilterConstants.GroupByMonth => "Theo tháng",
        _ => groupBy
    };

    private static string FormatChannel(string channel) => channel switch
    {
        ReportFilterConstants.ChannelAll => "Tất cả kênh",
        ReportFilterConstants.ChannelStandard => "Hợp đồng thường",
        ReportFilterConstants.ChannelRegular => "Khách quen",
        "MIXED" => "Hỗn hợp",
        _ => channel
    };
}
