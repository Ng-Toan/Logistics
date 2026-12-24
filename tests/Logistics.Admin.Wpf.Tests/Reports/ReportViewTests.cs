using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Reports;
using Logistics.Contracts.Reports;

namespace Logistics.Admin.Wpf.Tests.Reports;

public sealed class ReportViewTests
{
    private sealed class FakeReportApiClient : IReportApiClient
    {
        public Task<ReportSnapshot> GetSummaryAsync(ReportQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(BuildSampleSnapshot(query));

        public Task DownloadExportToFileAsync(
            ReportQuery query,
            string format,
            string destinationPath,
            IProgress<ReportExportProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public void FiltersOpenFromFullSurfaceAndAllGridsAreExplicitlyReadOnly() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var view = new ReportView(new FakeReportApiClient(), driverApiClient: null, autoLoad: false);
        var window = new Window { Content = view, Width = 1280, Height = 820 };
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            foreach (var name in new[] { "GroupByFilter", "ChannelFilter", "DriverFilter" })
            {
                var filter = Assert.IsType<ComboBox>(view.FindName(name));
                await WorkspaceChoiceFilterAssertions.OpensFromFullSurface(filter);
            }

            // DatePickers use short format so Vietnamese dates never clip; DriverFilter shows default option immediately.
            Assert.Equal(DatePickerFormat.Short, Assert.IsType<DatePicker>(view.FindName("FromDatePicker")).SelectedDateFormat);
            Assert.Equal(DatePickerFormat.Short, Assert.IsType<DatePicker>(view.FindName("ToDatePicker")).SelectedDateFormat);
            var driverFilter = Assert.IsType<ComboBox>(view.FindName("DriverFilter"));
            Assert.NotNull(driverFilter.SelectedItem);
            Assert.Equal("Tất cả tài xế", Assert.IsType<Logistics.Admin.Wpf.ViewModels.ReportFilterOption<long?>>(driverFilter.SelectedItem).Label);

            var pageScroll = Assert.IsType<ScrollViewer>(view.FindName("PageScrollViewer"));
            var tabControl = Assert.IsType<TabControl>(view.FindName("ReportTabControl"));
            Assert.True(pageScroll.IsAncestorOf(tabControl), "ReportTabControl must scroll inside the outer PageScrollViewer.");
            Assert.True(pageScroll.IsAncestorOf((DependencyObject)view.FindName("KpiRevenueValue")));

            // Tab 1 must not wrap its charts/cards in a second inner ScrollViewer.
            var overviewTab = Assert.IsType<TabItem>(tabControl.Items[0]);
            Assert.IsNotType<ScrollViewer>(overviewTab.Content);

            foreach (var gridName in new[] { "PeriodSeriesGrid", "TopCustomersGrid", "DriverOpsGrid", "IncidentCohortGrid" })
            {
                var grid = Assert.IsType<DataGrid>(view.FindName(gridName));
                Assert.True(grid.IsReadOnly, $"{gridName} must be read-only.");
                Assert.False(grid.AutoGenerateColumns, $"{gridName} must disable auto-generated columns.");
                Assert.True(!double.IsPositiveInfinity(grid.MaxHeight) && grid.MaxHeight >= 200, $"{gridName} must keep a finite MaxHeight for virtualization.");
                Assert.True(NestedScrollBehavior.GetForwardWheel(grid), $"{gridName} must forward wheel events to PageScrollViewer.");
            }

            // Dismiss button / ClearExportStatus hides the export progress strip when idle.
            view.ViewModel.CancelExport();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var exportStrip = Assert.IsType<Border>(view.FindName("ExportProgressStrip"));
            var dismissButton = Assert.IsType<Button>(view.FindName("DismissExportBannerButton"));
            Assert.Equal(Visibility.Visible, exportStrip.Visibility);
            Assert.Equal(Visibility.Visible, dismissButton.Visibility);
            view.ViewModel.ClearExportStatus();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Collapsed, exportStrip.Visibility);

            // Empty snapshot renders cleanly.
            view.RenderSnapshot(null);
            Assert.Equal("—", ((TextBlock)view.FindName("KpiRevenueValue")).Text);

            // Populated snapshot updates KPIs, plain Vietnamese caveat text, and dirty flag.
            await view.ViewModel.ApplyFiltersAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("15.000.000 đ", ((TextBlock)view.FindName("KpiRevenueValue")).Text);
            Assert.Equal("Chưa đủ căn cứ", ((TextBlock)view.FindName("KpiNetValue")).Text);
            var caveat = ((TextBlock)view.FindName("CaveatText")).Text;
            Assert.Contains("bảng lương nháp chưa chốt", caveat, StringComparison.Ordinal);
            Assert.DoesNotContain("thiếu/NEW", caveat, StringComparison.Ordinal);
            Assert.DoesNotContain("lỗi snapshot", caveat, StringComparison.Ordinal);

            // User-facing report labels avoid internal ticket IDs and technical jargon.
            var combinedUiText = string.Join("\n",
                ((TextBlock)view.FindName("KpiRevenueSub")).Text,
                ((TextBlock)view.FindName("PayrollCoverageText")).Text,
                ((TextBlock)view.FindName("SlaDetailText")).Text,
                ((TextBlock)view.FindName("IncidentBreakdownText")).Text,
                caveat);
            Assert.DoesNotContain("LOG-37", combinedUiText, StringComparison.Ordinal);
            Assert.DoesNotContain("SLA", combinedUiText, StringComparison.Ordinal);
            Assert.DoesNotContain("Sandbox", combinedUiText, StringComparison.Ordinal);
            Assert.DoesNotContain("Kỳ vọng", combinedUiText, StringComparison.Ordinal);
            Assert.DoesNotContain("Kênh: ALL", combinedUiText, StringComparison.Ordinal);
            Assert.Contains("Tất cả kênh", ((TextBlock)view.FindName("KpiRevenueSub")).Text, StringComparison.Ordinal);

            var dirtyBadge = (Border)view.FindName("DirtyBadge");
            Assert.Equal(Visibility.Collapsed, dirtyBadge.Visibility);
            view.ViewModel.EditOrderChannel = ReportFilterConstants.ChannelRegular;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Visible, dirtyBadge.Visibility);
        }
        finally
        {
            window.Close();
        }
    });

    private static ReportSnapshot BuildSampleSnapshot(ReportQuery query) =>
        new(
            GeneratedAtUtc: new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero),
            EffectiveQuery: query,
            RecognizedRevenue: new ReportRecognizedRevenue(15_000_000m, true, 3, [], []),
            CashCollected: new ReportCashCollected(10_000_000m, 7_000_000m, 3_000_000m, 0m, 2, [], [], []),
            Payroll: new ReportPayrollSummary(null, 4_000_000m, 4_000_000m, 0m, [new DateOnly(2026, 12, 1)], 1, 0, 1, 0, 0, 0, false, ReportFilterConstants.PayrollBasisNote),
            RevenueLessDriverPayrollVnd: null,
            RevenueLessDriverPayrollUnavailableReason: "Bảng lương chưa chốt đầy đủ.",
            RevenueAndCashSeries:
            [
                new ReportPeriodPoint(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 1), "01/12", 1, 5_000_000m, 4_000_000m)
            ],
            DeliverySla: new ReportDeliverySla(ReportFilterConstants.SlaCohortLabel, 2, 1, 3, 0, 0, 66.7m),
            TripCohort: new ReportTripCohort(
                ReportFilterConstants.TripCohortLabel,
                3,
                1,
                [new ReportStatusCount("COMPLETED", "Hoàn thành", 2), new ReportStatusCount("WAITING_ASSIGNMENT", "Chờ phân công", 1)]),
            IncidentCohort: new ReportIncidentCohort(
                ReportFilterConstants.IncidentCohortLabel,
                1,
                0,
                [new ReportStatusCount("TRAFFIC", "Ùn tắc giao thông", 1)],
                [new ReportStatusCount("OPEN", "Mới báo", 1)],
                [new ReportStatusCount("CAN_CONTINUE", "Có thể tiếp tục", 1)]),
            TopCustomers:
            [
                new ReportCustomerRow(1, "KH-01", "Khách A", "STANDARD", 3, 15_000_000m, 10_000_000m, 3, 2, 66.7m)
            ],
            DriverOperations:
            [
                new ReportDriverOperationsRow(1, "TX-01", "Nguyễn Văn Tài", 3, 2, 0, 0, 1, 1, 0)
            ],
            CompanyHeader: new ReportCompanyHeader("CÔNG TY LOGISTICS", null, null, null, null));
}
