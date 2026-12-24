using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Reports;

namespace Logistics.Admin.Wpf.Tests.Reports;

public sealed class ReportViewModelTests
{
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeReportApiClient : IReportApiClient
    {
        public Func<ReportQuery, CancellationToken, Task<ReportSnapshot>> SummaryHandler { get; set; } =
            (query, _) => Task.FromResult(BuildSnapshot(query));

        public Func<ReportQuery, string, string, IProgress<ReportExportProgress>?, CancellationToken, Task> ExportHandler { get; set; } =
            (_, _, _, _, _) => Task.CompletedTask;

        public Task<ReportSnapshot> GetSummaryAsync(ReportQuery query, CancellationToken cancellationToken = default) =>
            SummaryHandler(query, cancellationToken);

        public Task DownloadExportToFileAsync(
            ReportQuery query,
            string format,
            string destinationPath,
            IProgress<ReportExportProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            ExportHandler(query, format, destinationPath, progress, cancellationToken);
    }

    [Fact]
    public async Task PresetsAndDirtyIndicator_ExportAlwaysUsesAppliedQuery()
    {
        // 2026-12-24 10:00 UTC = 17:00 UTC+7
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        ReportQuery? exportedQuery = null;

        var fake = new FakeReportApiClient
        {
            ExportHandler = (query, _, _, _, _) =>
            {
                exportedQuery = query;
                return Task.CompletedTask;
            }
        };

        using var vm = new ReportViewModel(fake, clock);
        Assert.Equal(new DateOnly(2026, 12, 1), vm.EditFromDate);
        Assert.Equal(new DateOnly(2026, 12, 24), vm.EditToDate);
        Assert.False(vm.HasUnappliedFilterChanges);

        await vm.ApplyFiltersAsync();
        Assert.NotNull(vm.Snapshot);

        // User edits dates without pressing Apply -> dirty flag turns true.
        vm.ApplyPresetRange(ReportFilterConstants.PresetLastMonth);
        Assert.Equal(new DateOnly(2026, 11, 1), vm.EditFromDate);
        Assert.Equal(new DateOnly(2026, 11, 30), vm.EditToDate);
        Assert.True(vm.HasUnappliedFilterChanges);

        var ok = await vm.ExportAsync("XLSX", "C:\\temp\\out.xlsx");
        Assert.True(ok);
        Assert.NotNull(exportedQuery);
        // Must export the APPLIED December query, not the unapplied November edits!
        Assert.Equal(new DateOnly(2026, 12, 1), exportedQuery!.FromDate);
        Assert.Equal(new DateOnly(2026, 12, 24), exportedQuery.ToDate);
    }

    [Fact]
    public async Task ValidationError_PreservesEditableInputsAndPreviousSnapshot()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        var fake = new FakeReportApiClient();
        using var vm = new ReportViewModel(fake, clock);

        await vm.ApplyFiltersAsync();
        var previous = vm.Snapshot;

        vm.EditFromDate = new DateOnly(2026, 12, 20);
        vm.EditToDate = new DateOnly(2026, 12, 10);
        await vm.ApplyFiltersAsync();

        Assert.NotNull(vm.ErrorMessage);
        Assert.Same(previous, vm.Snapshot);
        Assert.Equal(new DateOnly(2026, 12, 20), vm.EditFromDate);
        Assert.Equal(new DateOnly(2026, 12, 10), vm.EditToDate);
    }

    [Fact]
    public async Task StaleLoadAndProgressCallbacks_AreIgnored()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        var firstLoadGate = new TaskCompletionSource<ReportSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        IProgress<ReportExportProgress>? firstProgress = null;
        var exportGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fake = new FakeReportApiClient
        {
            SummaryHandler = (query, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return firstLoadGate.Task;
                }

                return Task.FromResult(BuildSnapshot(query) with { GeneratedAtUtc = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero) });
            },
            ExportHandler = (_, _, _, progress, _) =>
            {
                firstProgress ??= progress;
                return exportGate.Task;
            }
        };

        using var vm = new ReportViewModel(fake, clock);
        var firstLoad = vm.ApplyFiltersAsync();
        vm.EditOrderChannel = ReportFilterConstants.ChannelRegular;
        var secondLoad = vm.ApplyFiltersAsync();
        await secondLoad;

        firstLoadGate.SetResult(BuildSnapshot(new ReportQuery(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 2))));
        await firstLoad;

        // Second load wins; first stale load must not overwrite AppliedQuery.
        Assert.Equal(ReportFilterConstants.ChannelRegular, vm.AppliedQuery.OrderChannel);

        var exportTask = vm.ExportAsync("CSV", "C:\\temp\\a.csv");
        vm.CancelExport();
        firstProgress?.Report(new ReportExportProgress("DOWNLOADING", false, 50, 100, "STALE_PROGRESS"));
        exportGate.SetResult();
        await exportTask;

        Assert.DoesNotContain("STALE_PROGRESS", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.False(vm.IsExporting);
    }

    private static ReportSnapshot BuildSnapshot(ReportQuery query) =>
        new(
            GeneratedAtUtc: new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero),
            EffectiveQuery: query,
            RecognizedRevenue: new ReportRecognizedRevenue(1_000_000m, true, 1, [], []),
            CashCollected: new ReportCashCollected(800_000m, 800_000m, 0m, 0m, 1, [], [], []),
            Payroll: new ReportPayrollSummary(null, 0m, 0m, 0m, [new DateOnly(2026, 12, 1)], 0, 0, 0, 0, 0, 0, false, ReportFilterConstants.PayrollBasisNote),
            RevenueLessDriverPayrollVnd: null,
            RevenueLessDriverPayrollUnavailableReason: "Chưa trọn tháng.",
            RevenueAndCashSeries: [],
            DeliverySla: new ReportDeliverySla(ReportFilterConstants.SlaCohortLabel, 1, 0, 1, 0, 0, 100m),
            TripCohort: new ReportTripCohort(ReportFilterConstants.TripCohortLabel, 1, 0, []),
            IncidentCohort: new ReportIncidentCohort(ReportFilterConstants.IncidentCohortLabel, 0, 0, [], [], []),
            TopCustomers: [],
            DriverOperations: [],
            CompanyHeader: new ReportCompanyHeader("CÔNG TY LOGISTICS", null, null, null, null));
}
