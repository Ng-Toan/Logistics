using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Reports;
using Microsoft.Win32;
using SkiaSharp;

namespace Logistics.Admin.Wpf.Views.Reports;

public partial class ReportView : UserControl
{
    private static readonly CultureInfo ViCulture = CultureInfo.GetCultureInfo("vi-VN");
    private static readonly SKColor[] PiePalette =
    [
        SKColor.Parse("#64748B"),
        SKColor.Parse("#3B82F6"),
        SKColor.Parse("#2563EB"),
        SKColor.Parse("#F59E0B"),
        SKColor.Parse("#8B5CF6"),
        SKColor.Parse("#16A34A"),
        SKColor.Parse("#DC2626"),
        SKColor.Parse("#94A3B8")
    ];

    private readonly IDriverApiClient? _driverApiClient;
    private readonly bool _autoLoad;
    private readonly DispatcherTimer _exportDismissTimer;
    private bool _syncingDates;
    private bool _loadedOnce;

    public ReportViewModel ViewModel { get; }

    public Action<string, string, string>? PreviewPdfHandler { get; set; }

    public ReportView(
        IReportApiClient apiClient,
        IDriverApiClient? driverApiClient = null,
        TimeProvider? clock = null,
        bool autoLoad = true)
    {
        InitializeComponent();
        _driverApiClient = driverApiClient;
        _autoLoad = autoLoad;
        ViewModel = new ReportViewModel(apiClient, clock);
        DataContext = ViewModel;

        SyncPickersFromViewModel();
        _exportDismissTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(4)
        };
        _exportDismissTimer.Tick += OnExportDismissTimerTick;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public sealed record IncidentBreakdownRow(string Group, string Label, int Count);

    public sealed record TopCustomerDisplayRow(
        string CustomerCode,
        string CustomerName,
        string ChannelLabel,
        int CompletedRequestCount,
        decimal RecognizedRevenueVnd,
        decimal CashCollectedVnd,
        decimal? OnTimePercentage);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_autoLoad || _loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        if (_driverApiClient is not null)
        {
            _ = ViewModel.LoadDriversAsync(_driverApiClient);
        }

        await ViewModel.ApplyFiltersAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _exportDismissTimer.Stop();
        _exportDismissTimer.Tick -= OnExportDismissTimerTick;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        ViewModel.Dispose();
    }

    private void OnExportDismissTimerTick(object? sender, EventArgs e)
    {
        _exportDismissTimer.Stop();
        ViewModel.ClearExportStatus();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnViewModelPropertyChanged(sender, e));
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(ReportViewModel.EditFromDate):
            case nameof(ReportViewModel.EditToDate):
                SyncPickersFromViewModel();
                break;
            case nameof(ReportViewModel.Snapshot):
                RenderSnapshot(ViewModel.Snapshot);
                break;
            case nameof(ReportViewModel.IsExporting):
            case nameof(ReportViewModel.ExportStatusMessage):
                var hasMessage = !string.IsNullOrWhiteSpace(ViewModel.ExportStatusMessage);
                ExportProgressStrip.Visibility =
                    ViewModel.IsExporting || hasMessage
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                CancelExportButton.Visibility = ViewModel.IsExporting ? Visibility.Visible : Visibility.Collapsed;
                DismissExportBannerButton.Visibility =
                    !ViewModel.IsExporting && hasMessage
                        ? Visibility.Visible
                        : Visibility.Collapsed;

                _exportDismissTimer.Stop();
                if (!ViewModel.IsExporting && hasMessage)
                {
                    _exportDismissTimer.Start();
                }

                break;
            case nameof(ReportViewModel.ErrorMessage):
                ErrorBanner.Visibility = string.IsNullOrWhiteSpace(ViewModel.ErrorMessage)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                break;
        }
    }

    private void SyncPickersFromViewModel()
    {
        _syncingDates = true;
        try
        {
            FromDatePicker.SelectedDate = ViewModel.EditFromDate.ToDateTime(TimeOnly.MinValue);
            ToDatePicker.SelectedDate = ViewModel.EditToDate.ToDateTime(TimeOnly.MinValue);
        }
        finally
        {
            _syncingDates = false;
        }
    }

    private void DatePicker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDates || DataContext is not ReportViewModel vm)
        {
            return;
        }

        if (FromDatePicker.SelectedDate is DateTime from)
        {
            vm.EditFromDate = DateOnly.FromDateTime(from);
        }

        if (ToDatePicker.SelectedDate is DateTime to)
        {
            vm.EditToDate = DateOnly.FromDateTime(to);
        }
    }

    private async void ApplyFilter_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.ApplyFiltersAsync();

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.RefreshAsync();

    private async void Preset7Days_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(ReportFilterConstants.PresetLast7Days);

    private async void PresetThisMonth_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(ReportFilterConstants.PresetThisMonth);

    private async void PresetLastMonth_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(ReportFilterConstants.PresetLastMonth);

    private async void PresetThisQuarter_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(ReportFilterConstants.PresetThisQuarter);

    private async void PresetThisYear_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(ReportFilterConstants.PresetThisYear);

    private async Task ApplyPresetAsync(string preset)
    {
        ViewModel.ApplyPresetRange(preset);
        await ViewModel.ApplyFiltersAsync();
    }

    private void CancelExport_Click(object sender, RoutedEventArgs e) =>
        ViewModel.CancelExport();

    private void DismissExportBanner_Click(object sender, RoutedEventArgs e)
    {
        _exportDismissTimer.Stop();
        ViewModel.ClearExportStatus();
    }

    private async void ExportExcel_Click(object sender, RoutedEventArgs e) =>
        await PromptAndExportAsync("XLSX", "Excel Workbook (*.xlsx)|*.xlsx", "xlsx");

    private async void ExportCsv_Click(object sender, RoutedEventArgs e) =>
        await PromptAndExportAsync("CSV", "CSV UTF-8 (*.csv)|*.csv", "csv");

    private async void PreviewPdf_Click(object sender, RoutedEventArgs e)
    {
        var exportedQuery = ViewModel.AppliedQuery;
        var tempDir = Path.Combine(Path.GetTempPath(), "LogisticsReportPreview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempPdfPath = Path.Combine(tempDir, "report.pdf");

        var ok = await ViewModel.ExportAsync(ReportFilterConstants.FormatPdf, tempPdfPath);
        if (!ok || !File.Exists(tempPdfPath))
        {
            TryDeleteDirectory(tempDir);
            return;
        }

        var title = $"Xem trước Báo cáo ({exportedQuery.FromDate:dd/MM/yyyy} – {exportedQuery.ToDate:dd/MM/yyyy})";
        if (PreviewPdfHandler is not null)
        {
            PreviewPdfHandler(tempPdfPath, tempDir, title);
            return;
        }

        var previewWindow = new ReportPreviewWindow(tempPdfPath, tempDir, title, Window.GetWindow(this));
        previewWindow.Show();
    }

    private async Task PromptAndExportAsync(string format, string filter, string extension)
    {
        var q = ViewModel.AppliedQuery;
        var dialog = new SaveFileDialog
        {
            Title = "Lưu báo cáo",
            Filter = filter,
            DefaultExt = $".{extension}",
            FileName = $"logistics-report-{q.FromDate:yyyyMMdd}-{q.ToDate:yyyyMMdd}.{extension}"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await ViewModel.ExportAsync(format, dialog.FileName);
    }

    internal void RenderSnapshot(ReportSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            KpiRevenueValue.Text = "—";
            KpiCashValue.Text = "—";
            KpiNetValue.Text = "—";
            KpiSlaValue.Text = "—";
            CaveatBanner.Visibility = Visibility.Collapsed;
            PeriodSeriesGrid.ItemsSource = null;
            TopCustomersGrid.ItemsSource = null;
            DriverOpsGrid.ItemsSource = null;
            IncidentCohortGrid.ItemsSource = null;
            TrendChart.Series = [];
            TripStatusChart.Series = [];
            DriverOpsChart.Series = [];
            return;
        }

        // KPI Cards
        KpiRevenueValue.Text = FormatMoney(snapshot.RecognizedRevenue.KnownAmountVnd);
        KpiRevenueSub.Text =
            $"{snapshot.RecognizedRevenue.EligibleRequestCount} đơn hợp lệ • {FormatChannelLabel(snapshot.EffectiveQuery.OrderChannel)}"
            + (snapshot.RecognizedRevenue.IsComplete ? string.Empty : " (chưa đầy đủ)");

        KpiCashValue.Text = FormatMoney(snapshot.CashCollected.TotalVnd);
        KpiCashSub.Text =
            $"{snapshot.CashCollected.TransactionCount} giao dịch • Chuẩn: {FormatShortMoney(snapshot.CashCollected.StandardVnd)} | Quen: {FormatShortMoney(snapshot.CashCollected.RegularVnd)}";

        if (snapshot.RevenueLessDriverPayrollVnd is decimal net)
        {
            KpiNetValue.Text = FormatMoney(net);
            KpiNetSub.Text = $"Lương tài xế chốt: {FormatMoney(snapshot.Payroll.FinalizedKnownAmountVnd)}";
        }
        else
        {
            KpiNetValue.Text = "Chưa đủ căn cứ";
            KpiNetSub.Text = snapshot.RevenueLessDriverPayrollUnavailableReason
                ?? $"Lương biết được: {FormatMoney(snapshot.Payroll.FinalizedKnownAmountVnd)}";
        }

        if (snapshot.DeliverySla.OnTimePercentage is decimal slaPct)
        {
            KpiSlaValue.Text = $"{slaPct:0.0}%";
            SlaBar.Value = (double)Math.Clamp(slaPct, 0m, 100m);
            SlaBarText.Text = $"{slaPct:0.0}%";
        }
        else
        {
            KpiSlaValue.Text = "Chưa có mẫu";
            SlaBar.Value = 0;
            SlaBarText.Text = "—";
        }

        KpiSlaSub.Text =
            $"{snapshot.DeliverySla.OnTimeCount}/{snapshot.DeliverySla.EvaluatedCount} đơn đạt • {snapshot.TripCohort.TotalTrips} chuyến dự kiến";

        // Caveat banner
        var caveats = new List<string>();
        if (snapshot.IsEvidenceUnavailable)
        {
            caveats.Add("Chưa có dữ liệu hoàn tất vận chuyển từ cơ sở dữ liệu.");
        }

        if (snapshot.RecognizedRevenue.PeriodExclusions.Count > 0)
        {
            caveats.Add($"{snapshot.RecognizedRevenue.PeriodExclusions.Count} đơn loại trừ trong kỳ.");
        }

        if (snapshot.RecognizedRevenue.UnattributedFinanceIssues.Count > 0)
        {
            caveats.Add($"{snapshot.RecognizedRevenue.UnattributedFinanceIssues.Count} đơn thiếu căn cứ xác định kỳ.");
        }

        if (!snapshot.Payroll.IsCoverageComplete)
        {
            var payrollParts = new List<string>();
            if (snapshot.Payroll.DraftCount > 0)
            {
                payrollParts.Add($"{snapshot.Payroll.DraftCount} bảng lương nháp chưa chốt");
            }

            if (snapshot.Payroll.MissingOrNewCount > 0)
            {
                payrollParts.Add($"còn {snapshot.Payroll.MissingOrNewCount} tài xế chưa lập bảng lương");
            }

            if (snapshot.Payroll.InvalidStatementsCount > 0)
            {
                payrollParts.Add($"{snapshot.Payroll.InvalidStatementsCount} phiếu lương thiếu dữ liệu tiền lương");
            }

            if (payrollParts.Count > 0)
            {
                caveats.Add($"Bảng lương trong kỳ chưa đầy đủ ({string.Join(", ", payrollParts)}) — tạm chưa tính chênh lệch Doanh thu − Lương.");
            }
        }

        if (snapshot.CashCollected.AttributionIssues.Count > 0)
        {
            caveats.Add($"{snapshot.CashCollected.AttributionIssues.Count} phiếu thu chưa gán kênh.");
        }

        CaveatText.Text = caveats.Count > 0 ? "Lưu ý dữ liệu: " + string.Join(" ", caveats) : string.Empty;
        CaveatBanner.Visibility = caveats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Text summaries
        TripCohortSubtitle.Text = $"{snapshot.TripCohort.CohortLabel} (Tổng: {snapshot.TripCohort.TotalTrips}, chưa phân công: {snapshot.TripCohort.UnassignedTrips})";
        TopCustomersNote.Text = snapshot.TopCustomersCohortNote;

        var purposeLines = snapshot.CashCollected.ByPurpose.Count == 0
            ? "Chưa có giao dịch thực thu."
            : string.Join("\n", snapshot.CashCollected.ByPurpose.Select(b => $"• {b.Label}: {FormatMoney(b.AmountVnd)} ({b.TransactionCount} GD)"));
        var providerLines = snapshot.CashCollected.ByProvider.Count == 0
            ? string.Empty
            : "\n" + string.Join("\n", snapshot.CashCollected.ByProvider.Select(b => $"• {b.Label}: {FormatMoney(b.AmountVnd)} ({b.TransactionCount} GD)"));
        CashBreakdownText.Text = "Thực thu theo mục đích & cổng thanh toán:\n" + purposeLines + providerLines;

        var contLines = snapshot.IncidentCohort.ByContinuationStatus
            .Where(s => s.Count > 0)
            .Select(s => $"• {s.Label}: {s.Count}")
            .ToArray();
        IncidentBreakdownText.Text =
            $"{snapshot.IncidentCohort.CohortLabel} (Tổng: {snapshot.IncidentCohort.TotalIncidents}, chưa rõ tài xế: {snapshot.IncidentCohort.UnknownDriverIncidents}):\n"
            + (contLines.Length == 0 ? "Không ghi nhận sự cố trong kỳ." : string.Join("\n", contLines));

        PayrollCoverageText.Text =
            $"Tháng áp dụng: {string.Join(", ", snapshot.Payroll.IncludedMonths.Select(m => m.ToString("MM/yyyy")))}\n"
            + $"• Cần lập trong kỳ: {snapshot.Payroll.ExpectedDriverMonthCount} bảng lương\n"
            + $"• Đã chốt duyệt: {snapshot.Payroll.ApprovedCount} | Đã chi trả: {snapshot.Payroll.PaidCount}\n"
            + $"• Đang nháp: {snapshot.Payroll.DraftCount} | Chưa lập: {snapshot.Payroll.MissingOrNewCount} | Lỗi dữ liệu: {snapshot.Payroll.InvalidStatementsCount}\n"
            + $"• Lương đã chốt: {FormatMoney(snapshot.Payroll.BaseKnownVnd)} | Phụ cấp bổ sung: {FormatMoney(snapshot.Payroll.SupplementsKnownVnd)}";
        PayrollBasisText.Text = snapshot.Payroll.BasisNote;

        SlaDetailText.Text =
            $"Đúng hạn: {snapshot.DeliverySla.OnTimeCount} • Trễ: {snapshot.DeliverySla.LateCount} • "
            + $"Chưa đủ dữ liệu: {snapshot.DeliverySla.UnevaluatedCount} • Chưa xác định kỳ: {snapshot.DeliverySla.UnattributedOperationalCount}";

        // Grids
        PeriodSeriesGrid.ItemsSource = snapshot.RevenueAndCashSeries;
        TopCustomersGrid.ItemsSource = snapshot.TopCustomers
            .Select(c => new TopCustomerDisplayRow(
                c.CustomerCode,
                c.CustomerName,
                FormatChannelLabel(c.OrderChannel),
                c.CompletedRequestCount,
                c.RecognizedRevenueVnd,
                c.CashCollectedVnd,
                c.OnTimePercentage))
            .ToArray();
        DriverOpsGrid.ItemsSource = snapshot.DriverOperations;

        var incidentRows = snapshot.IncidentCohort.ByType.Select(x => new IncidentBreakdownRow("Loại sự cố", x.Label, x.Count))
            .Concat(snapshot.IncidentCohort.ByCurrentStatus.Select(x => new IncidentBreakdownRow("Trạng thái hiện tại", x.Label, x.Count)))
            .Concat(snapshot.IncidentCohort.ByContinuationStatus.Select(x => new IncidentBreakdownRow("Khả năng tiếp tục", x.Label, x.Count)))
            .ToArray();
        IncidentCohortGrid.ItemsSource = incidentRows;

        // LiveCharts2 Charts
        RenderCharts(snapshot);
    }

    private void RenderCharts(ReportSnapshot snapshot)
    {
        var labels = snapshot.RevenueAndCashSeries.Select(p => p.Label).ToArray();
        var revenueValues = snapshot.RevenueAndCashSeries.Select(p => p.RecognizedRevenueVnd).ToArray();
        var cashValues = snapshot.RevenueAndCashSeries.Select(p => p.CashCollectedVnd).ToArray();

        TrendChart.Series =
        [
            new ColumnSeries<decimal>
            {
                Name = "Doanh thu ghi nhận",
                Values = revenueValues,
                Fill = new SolidColorPaint(SKColor.Parse("#2563EB")),
                MaxBarWidth = 28
            },
            new LineSeries<decimal>
            {
                Name = "Thực thu trong kỳ",
                Values = cashValues,
                Stroke = new SolidColorPaint(SKColor.Parse("#16A34A"), 2.5f),
                GeometryStroke = new SolidColorPaint(SKColor.Parse("#16A34A"), 2f),
                GeometrySize = 6,
                Fill = null
            }
        ];
        TrendChart.XAxes = [new Axis { Labels = labels, TextSize = 11 }];
        TrendChart.YAxes = [new Axis { Labeler = value => FormatShortMoney((decimal)value), TextSize = 11 }];

        var nonZeroStatuses = snapshot.TripCohort.ByCurrentStatus.Where(s => s.Count > 0).ToArray();
        TripStatusChart.Series = nonZeroStatuses.Length == 0
            ? []
            : nonZeroStatuses
                .Select((s, index) => (ISeries)new PieSeries<int>
                {
                    Name = s.Label,
                    Values = [s.Count],
                    InnerRadius = 52,
                    Fill = new SolidColorPaint(PiePalette[index % PiePalette.Length])
                })
                .ToArray();

        var topDrivers = snapshot.DriverOperations.Take(10).ToArray();
        DriverOpsChart.Series = topDrivers.Length == 0
            ? []
            :
            [
                new RowSeries<int>
                {
                    Name = "Chuyến hoàn thành",
                    Values = topDrivers.Select(d => d.CompletedTrips).ToArray(),
                    Fill = new SolidColorPaint(SKColor.Parse("#2563EB"))
                },
                new RowSeries<int>
                {
                    Name = "Sự cố",
                    Values = topDrivers.Select(d => d.IncidentCount).ToArray(),
                    Fill = new SolidColorPaint(SKColor.Parse("#DC2626"))
                }
            ];
        DriverOpsChart.YAxes = [new Axis { Labels = topDrivers.Select(d => d.DriverName).ToArray(), TextSize = 11 }];
        DriverOpsChart.XAxes = [new Axis { MinLimit = 0, MinStep = 1, TextSize = 11 }];
    }

    private static string FormatMoney(decimal value) =>
        value.ToString("N0", ViCulture) + " đ";

    private static string FormatChannelLabel(string channel) => channel switch
    {
        ReportFilterConstants.ChannelAll => "Tất cả kênh",
        ReportFilterConstants.ChannelStandard => "Hợp đồng thường",
        ReportFilterConstants.ChannelRegular => "Khách quen",
        "MIXED" => "Hỗn hợp",
        _ => channel
    };

    private static string FormatShortMoney(decimal value)
    {
        var abs = Math.Abs(value);
        if (abs >= 1_000_000_000m)
        {
            return $"{value / 1_000_000_000m:0.#} tỷ";
        }

        if (abs >= 1_000_000m)
        {
            return $"{value / 1_000_000m:0.#} tr";
        }

        if (abs >= 1_000m)
        {
            return $"{value / 1_000m:0.#}k";
        }

        return value.ToString("0", ViCulture);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp preview folder.
        }
    }
}
