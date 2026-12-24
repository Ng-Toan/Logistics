using System.Globalization;
using Logistics.Application.Reports;
using Logistics.Contracts.Reports;
using Logistics.Infrastructure.Common;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;

namespace Logistics.Infrastructure.Reports.Exporters;

public sealed class PdfReportExporter : IReportExporter
{
    private static readonly CultureInfo ViCulture = CultureInfo.GetCultureInfo("vi-VN");
    private static readonly Color HeaderFill = Color.FromRgb(238, 243, 249);
    private static readonly Color BorderGray = Color.FromRgb(203, 213, 225);
    private static readonly Color AccentBlue = Color.FromRgb(37, 99, 235);
    private static readonly Color MutedSlate = Color.FromRgb(100, 116, 139);

    public string Format => ReportFilterConstants.FormatPdf;
    public string ContentType => "application/pdf";
    public string FileExtension => "pdf";

    public Task ExportAsync(
        ReportSnapshot snapshot,
        Stream output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        LogisticsPdfFontResolver.EnsureRegistered();

        var doc = new Document();
        doc.Info.Title = $"Báo cáo & Thống kê {snapshot.EffectiveQuery.FromDate:dd/MM/yyyy} - {snapshot.EffectiveQuery.ToDate:dd/MM/yyyy}";
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = LogisticsPdfFontResolver.FontFamilyName;
        normal.Font.Size = 9;
        normal.ParagraphFormat.SpaceAfter = Unit.FromPoint(3);

        var section = doc.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.TopMargin = Unit.FromCentimeter(1.6);
        section.PageSetup.BottomMargin = Unit.FromCentimeter(1.6);
        section.PageSetup.LeftMargin = Unit.FromCentimeter(1.5);
        section.PageSetup.RightMargin = Unit.FromCentimeter(1.5);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 8;
        footer.Format.Font.Color = MutedSlate;
        footer.AddText($"Báo cáo Logistics ({snapshot.EffectiveQuery.FromDate:dd/MM/yyyy} - {snapshot.EffectiveQuery.ToDate:dd/MM/yyyy}) - Trang ");
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();

        AddHeader(section, snapshot);
        AddKpiTable(section, snapshot);
        AddPeriodSeriesTable(section, snapshot);
        AddTopCustomersTable(section, snapshot);
        AddDriversTable(section, snapshot);
        AddCohortsSection(section, snapshot);
        AddNotesAndExclusions(section, snapshot);

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        renderer.PdfDocument.Save(output, false);

        return Task.CompletedTask;
    }

    private static void AddHeader(Section section, ReportSnapshot snapshot)
    {
        var headerTable = section.AddTable();
        headerTable.Borders.Visible = false;
        headerTable.AddColumn(Unit.FromCentimeter(3.0));
        headerTable.AddColumn(Unit.FromCentimeter(15.0));

        var row = headerTable.AddRow();
        if (snapshot.CompanyHeader.LogoBytes is { Length: > 0 } logo)
        {
            var image = row.Cells[0].AddImage("base64:" + Convert.ToBase64String(logo));
            image.Width = Unit.FromCentimeter(2.2);
            image.LockAspectRatio = true;
        }
        else
        {
            var badge = row.Cells[0].AddParagraph("LOGISTICS");
            badge.Format.Font.Bold = true;
            badge.Format.Font.Color = AccentBlue;
        }

        var company = row.Cells[1].AddParagraph(snapshot.CompanyHeader.CompanyName);
        company.Format.Font.Bold = true;
        company.Format.Font.Size = 11;

        var metaParts = new[]
        {
            snapshot.CompanyHeader.Address,
            string.IsNullOrWhiteSpace(snapshot.CompanyHeader.Phone) ? null : $"ĐT: {snapshot.CompanyHeader.Phone}",
            string.IsNullOrWhiteSpace(snapshot.CompanyHeader.Email) ? null : $"Email: {snapshot.CompanyHeader.Email}"
        }.Where(p => !string.IsNullOrWhiteSpace(p));

        if (metaParts.Any())
        {
            var contact = row.Cells[1].AddParagraph(string.Join(" | ", metaParts));
            contact.Format.Font.Size = 8;
            contact.Format.Font.Color = MutedSlate;
        }

        var title = section.AddParagraph("BÁO CÁO & THỐNG KÊ HOẠT ĐỘNG");
        title.Format.SpaceBefore = Unit.FromPoint(10);
        title.Format.Alignment = ParagraphAlignment.Center;
        title.Format.Font.Bold = true;
        title.Format.Font.Size = 14;

        var subtitle = section.AddParagraph(
            $"Kỳ báo cáo: {snapshot.EffectiveQuery.FromDate:dd/MM/yyyy} – {snapshot.EffectiveQuery.ToDate:dd/MM/yyyy}  |  "
            + $"Nhóm: {FormatGroupBy(snapshot.EffectiveQuery.GroupBy)}  |  Kênh đơn: {FormatChannel(snapshot.EffectiveQuery.OrderChannel)}  |  "
            + $"Lọc tài xế (vận hành): {(snapshot.EffectiveQuery.OperationsDriverId?.ToString(CultureInfo.InvariantCulture) ?? "Tất cả")}");
        subtitle.Format.Alignment = ParagraphAlignment.Center;
        subtitle.Format.Font.Size = 8.5;
        subtitle.Format.Font.Color = MutedSlate;
        subtitle.Format.SpaceAfter = Unit.FromPoint(8);
    }

    private static void AddKpiTable(Section section, ReportSnapshot snapshot)
    {
        AddSectionTitle(section, "1. Tổng hợp chỉ tiêu chính");
        var table = CreateStyledTable(section, [4.5, 4.5, 4.5, 4.5]);
        var head = table.AddRow();
        head.Shading.Color = HeaderFill;
        head.Format.Font.Bold = true;
        head.Cells[0].AddParagraph("Doanh thu ghi nhận");
        head.Cells[1].AddParagraph("Thực thu trong kỳ");
        head.Cells[2].AddParagraph("Doanh thu trừ lương tài xế");
        head.Cells[3].AddParagraph("Tỷ lệ giao đúng hạn");

        var val = table.AddRow();
        val.Format.Font.Bold = true;
        val.Format.Font.Size = 10.5;
        val.Cells[0].AddParagraph(Money(snapshot.RecognizedRevenue.KnownAmountVnd));
        val.Cells[1].AddParagraph(Money(snapshot.CashCollected.TotalVnd));
        val.Cells[2].AddParagraph(snapshot.RevenueLessDriverPayrollVnd is decimal net
            ? Money(net)
            : "Chưa đủ căn cứ");
        val.Cells[3].AddParagraph(snapshot.DeliverySla.OnTimePercentage is decimal pct
            ? $"{pct:0.0}%"
            : "Chưa có mẫu");

        var note = table.AddRow();
        note.Format.Font.Size = 7.5;
        note.Format.Font.Color = MutedSlate;
        note.Cells[0].AddParagraph($"{snapshot.RecognizedRevenue.EligibleRequestCount} đơn hợp lệ");
        note.Cells[1].AddParagraph($"{snapshot.CashCollected.TransactionCount} giao dịch");
        note.Cells[2].AddParagraph(snapshot.RevenueLessDriverPayrollUnavailableReason
            ?? $"Lương chốt: {Money(snapshot.Payroll.FinalizedKnownAmountVnd)}");
        note.Cells[3].AddParagraph($"{snapshot.DeliverySla.OnTimeCount}/{snapshot.DeliverySla.EvaluatedCount} đơn đạt chuẩn");
    }

    private static void AddPeriodSeriesTable(Section section, ReportSnapshot snapshot)
    {
        AddSectionTitle(section, "2. Diễn biến doanh thu & thực thu theo kỳ");
        var table = CreateStyledTable(section, [4.0, 2.5, 5.7, 5.8]);
        AddTableHeader(table, ["Kỳ", "Số đơn", "Doanh thu (VND)", "Thực thu (VND)"]);

        if (snapshot.RevenueAndCashSeries.Count == 0)
        {
            AddEmptyRow(table, 4, "Không có dữ liệu trong kỳ đã chọn.");
            return;
        }

        foreach (var point in snapshot.RevenueAndCashSeries)
        {
            var r = table.AddRow();
            r.Cells[0].AddParagraph(point.Label);
            r.Cells[1].AddParagraph(point.CompletedRequestCount.ToString(CultureInfo.InvariantCulture));
            r.Cells[1].Format.Alignment = ParagraphAlignment.Right;
            r.Cells[2].AddParagraph(Money(point.RecognizedRevenueVnd));
            r.Cells[2].Format.Alignment = ParagraphAlignment.Right;
            r.Cells[3].AddParagraph(Money(point.CashCollectedVnd));
            r.Cells[3].Format.Alignment = ParagraphAlignment.Right;
        }
    }

    private static void AddTopCustomersTable(Section section, ReportSnapshot snapshot)
    {
        AddSectionTitle(section, "3. Top 20 khách hàng theo doanh thu ghi nhận");
        var footnote = section.AddParagraph(snapshot.TopCustomersCohortNote);
        footnote.Format.Font.Size = 7.5;
        footnote.Format.Font.Italic = true;
        footnote.Format.Font.Color = MutedSlate;

        var table = CreateStyledTable(section, [2.2, 5.6, 2.0, 1.8, 3.2, 3.2]);
        AddTableHeader(table, ["Mã KH", "Khách hàng", "Kênh", "Đơn", "Doanh thu", "Thực thu kỳ"]);

        if (snapshot.TopCustomers.Count == 0)
        {
            AddEmptyRow(table, 6, "Chưa có khách hàng ghi nhận doanh thu trong kỳ.");
            return;
        }

        foreach (var c in snapshot.TopCustomers)
        {
            var r = table.AddRow();
            r.Cells[0].AddParagraph(c.CustomerCode);
            r.Cells[1].AddParagraph(c.CustomerName);
            r.Cells[2].AddParagraph(FormatChannel(c.OrderChannel));
            r.Cells[3].AddParagraph(c.CompletedRequestCount.ToString(CultureInfo.InvariantCulture));
            r.Cells[3].Format.Alignment = ParagraphAlignment.Right;
            r.Cells[4].AddParagraph(Money(c.RecognizedRevenueVnd));
            r.Cells[4].Format.Alignment = ParagraphAlignment.Right;
            r.Cells[5].AddParagraph(Money(c.CashCollectedVnd));
            r.Cells[5].Format.Alignment = ParagraphAlignment.Right;
        }
    }

    private static void AddDriversTable(Section section, ReportSnapshot snapshot)
    {
        AddSectionTitle(section, "4. Tổng hợp chuyến & sự cố theo tài xế");
        var table = CreateStyledTable(section, [2.4, 5.4, 1.8, 2.0, 1.8, 1.8, 2.8]);
        AddTableHeader(table, ["Mã TX", "Tài xế", "Tổng", "Hoàn thành", "Lỗi", "Hủy", "Sự cố / Dừng"]);

        if (snapshot.DriverOperations.Count == 0)
        {
            AddEmptyRow(table, 7, "Không có chuyến hoặc sự cố phát sinh trong kỳ.");
            return;
        }

        foreach (var d in snapshot.DriverOperations)
        {
            var r = table.AddRow();
            r.Cells[0].AddParagraph(d.DriverCode);
            r.Cells[1].AddParagraph(d.DriverName);
            r.Cells[2].AddParagraph(d.TotalTrips.ToString(CultureInfo.InvariantCulture));
            r.Cells[2].Format.Alignment = ParagraphAlignment.Right;
            r.Cells[3].AddParagraph(d.CompletedTrips.ToString(CultureInfo.InvariantCulture));
            r.Cells[3].Format.Alignment = ParagraphAlignment.Right;
            r.Cells[4].AddParagraph(d.FailedTrips.ToString(CultureInfo.InvariantCulture));
            r.Cells[4].Format.Alignment = ParagraphAlignment.Right;
            r.Cells[5].AddParagraph(d.CancelledTrips.ToString(CultureInfo.InvariantCulture));
            r.Cells[5].Format.Alignment = ParagraphAlignment.Right;
            r.Cells[6].AddParagraph($"{d.IncidentCount} / {d.CannotContinueIncidentCount}");
            r.Cells[6].Format.Alignment = ParagraphAlignment.Right;
        }
    }

    private static void AddCohortsSection(Section section, ReportSnapshot snapshot)
    {
        AddSectionTitle(section, "5. Cơ cấu trạng thái chuyến & sự cố");
        var tripNote = section.AddParagraph($"{snapshot.TripCohort.CohortLabel} (Tổng: {snapshot.TripCohort.TotalTrips}, chưa phân công: {snapshot.TripCohort.UnassignedTrips}): "
            + string.Join(" | ", snapshot.TripCohort.ByCurrentStatus.Where(s => s.Count > 0).Select(s => $"{s.Label}: {s.Count}")));
        tripNote.Format.Font.Size = 8.5;

        var incidentNote = section.AddParagraph($"{snapshot.IncidentCohort.CohortLabel} (Tổng: {snapshot.IncidentCohort.TotalIncidents}, không rõ tài xế: {snapshot.IncidentCohort.UnknownDriverIncidents}): "
            + string.Join(" | ", snapshot.IncidentCohort.ByContinuationStatus.Where(s => s.Count > 0).Select(s => $"{s.Label}: {s.Count}")));
        incidentNote.Format.Font.Size = 8.5;
    }

    private static void AddNotesAndExclusions(Section section, ReportSnapshot snapshot)
    {
        AddSectionTitle(section, "6. Ghi chú dữ liệu & độ tin cậy");
        var p1 = section.AddParagraph($"Cơ sở tính lương: {snapshot.Payroll.BasisNote}");
        p1.Format.Font.Size = 8;

        var p2 = section.AddParagraph(
            $"Tình trạng bảng lương: Cần lập {snapshot.Payroll.ExpectedDriverMonthCount} bảng lương; "
            + $"đã chốt duyệt {snapshot.Payroll.ApprovedCount}, đã chi trả {snapshot.Payroll.PaidCount}; "
            + $"đang nháp {snapshot.Payroll.DraftCount}, chưa lập {snapshot.Payroll.MissingOrNewCount}, "
            + $"lỗi dữ liệu {snapshot.Payroll.InvalidStatementsCount}.");
        p2.Format.Font.Size = 8;

        if (snapshot.RecognizedRevenue.PeriodExclusions.Count > 0
            || snapshot.RecognizedRevenue.UnattributedFinanceIssues.Count > 0)
        {
            var p3 = section.AddParagraph(
                $"Loại trừ doanh thu trong kỳ: {snapshot.RecognizedRevenue.PeriodExclusions.Count} đơn. "
                + $"Thiếu căn cứ xác định kỳ: {snapshot.RecognizedRevenue.UnattributedFinanceIssues.Count} đơn.");
            p3.Format.Font.Size = 8;
            p3.Format.Font.Color = Color.FromRgb(180, 83, 9);
        }
    }

    private static void AddSectionTitle(Section section, string text)
    {
        var p = section.AddParagraph(text);
        p.Format.Font.Bold = true;
        p.Format.Font.Size = 10.5;
        p.Format.Font.Color = Color.FromRgb(23, 32, 51);
        p.Format.SpaceBefore = Unit.FromPoint(9);
        p.Format.SpaceAfter = Unit.FromPoint(3);
        p.Format.KeepWithNext = true;
    }

    private static Table CreateStyledTable(Section section, double[] widthsCm)
    {
        var table = section.AddTable();
        table.Borders.Width = 0.4;
        table.Borders.Color = BorderGray;
        foreach (var w in widthsCm)
        {
            table.AddColumn(Unit.FromCentimeter(w));
        }

        return table;
    }

    private static void AddTableHeader(Table table, string[] labels)
    {
        var header = table.AddRow();
        header.HeadingFormat = true;
        header.Shading.Color = HeaderFill;
        header.Format.Font.Bold = true;
        header.Format.Font.Size = 8.5;
        for (var i = 0; i < labels.Length; i++)
        {
            header.Cells[i].AddParagraph(labels[i]);
        }
    }

    private static void AddEmptyRow(Table table, int colCount, string text)
    {
        var row = table.AddRow();
        row.Cells[0].MergeRight = colCount - 1;
        var p = row.Cells[0].AddParagraph(text);
        p.Format.Alignment = ParagraphAlignment.Center;
        p.Format.Font.Color = MutedSlate;
    }

    private static string Money(decimal value) =>
        value.ToString("N0", ViCulture) + " đ";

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
