using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.AuditLogs;
using Logistics.Contracts.AuditLogs;

namespace Logistics.Admin.Wpf.Tests.AuditLogs;

public sealed class AuditLogTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubAuditApi : IAuditLogApiClient
    {
        public Func<AuditLogQuery, CancellationToken, Task<AuditLogPageResponse>> OnGetLogs { get; set; } =
            (_, _) => Task.FromResult(EmptyPage());
        public Func<long, CancellationToken, Task<AuditLogDetailResponse>> OnGetDetail { get; set; } =
            (id, _) => Task.FromResult(SampleDetail(id));

        public Task<AuditLogPageResponse> GetLogsAsync(AuditLogQuery query, CancellationToken ct = default) =>
            OnGetLogs(query, ct);

        public Task<AuditLogDetailResponse> GetDetailAsync(long id, CancellationToken ct = default) =>
            OnGetDetail(id, ct);
    }

    private static AuditLogPageResponse EmptyPage() =>
        new([], 1, 20, 0, 1, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 30), [], []);

    private static AuditLogSummaryItem SampleSummary(long id, string actorType = "ADMIN", string action = "DRIVER_UPDATED") =>
        new(
            id,
            new DateTimeOffset(2026, 12, 25, 0, 30, 0, TimeSpan.Zero), // 07:30:00 UTC+7
            actorType,
            actorType is "SYSTEM" or "CUSTOMER_EMAIL" ? null : 1,
            actorType is "SYSTEM" or "CUSTOMER_EMAIL" ? null : "admin",
            action,
            "DRIVER",
            id,
            $"Entry {id}",
            null,
            HasMetadata: true);

    private static AuditLogDetailResponse SampleDetail(long id, string? metadata = "{\n  \"token\": \"[ĐÃ ẨN]\"\n}") =>
        new(
            id,
            new DateTimeOffset(2026, 12, 25, 0, 30, 0, TimeSpan.Zero),
            "ADMIN",
            1,
            "admin",
            "DRIVER_UPDATED",
            "DRIVER",
            id,
            $"Entry {id}",
            "Cập nhật thông tin",
            HasMetadata: metadata is not null,
            "corr-1",
            "127.0.0.1",
            "WPF",
            metadata);

    [Fact]
    public async Task FilterChangeCancelsAndInvalidatesInFlightDetail()
    {
        var detailTcs = new TaskCompletionSource<AuditLogDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedDetailToken = CancellationToken.None;
        var api = new StubAuditApi
        {
            OnGetDetail = (_, ct) =>
            {
                capturedDetailToken = ct;
                return detailTcs.Task; // Intentionally ignores CancellationToken to test generation guard.
            }
        };

        var vm = new AuditLogViewModel(api, new FixedClock(new DateTimeOffset(2026, 12, 25, 1, 0, 0, TimeSpan.Zero)));
        var row = new AuditLogRowItem(SampleSummary(10));
        var selectTask = vm.SelectRowAsync(row);

        // Changing any filter must immediately cancel detail CTS and clear selection/detail.
        vm.SearchText = "driver";
        Assert.True(capturedDetailToken.IsCancellationRequested);
        Assert.Null(vm.SelectedItem);
        Assert.Null(vm.Detail);

        // Even if the ignored transport completes late, detail must stay null.
        detailTcs.TrySetResult(SampleDetail(10));
        await selectTask;
        Assert.Null(vm.Detail);
        Assert.False(vm.IsLoadingDetail);
    }

    [Fact]
    public async Task OutOfOrderListResponsesIgnoreStaleResult()
    {
        var firstTcs = new TaskCompletionSource<AuditLogPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTcs = new TaskCompletionSource<AuditLogPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = 0;

        var api = new StubAuditApi
        {
            OnGetLogs = (_, _) =>
            {
                call++;
                return call == 1 ? firstTcs.Task : secondTcs.Task;
            }
        };

        var vm = new AuditLogViewModel(api);
        var load1 = vm.LoadAsync(1);
        var load2 = vm.LoadAsync(2);

        secondTcs.TrySetResult(new AuditLogPageResponse(
            [SampleSummary(202)],
            2, 20, 40, 2,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 30),
            ["DRIVER_UPDATED"],
            ["DRIVER"]));
        await load2;

        firstTcs.TrySetResult(new AuditLogPageResponse(
            [SampleSummary(101)],
            1, 20, 40, 2,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 30),
            ["SETTINGS_UPDATED"],
            ["SYSTEM_SETTING"]));
        await load1;

        Assert.Equal(2, vm.CurrentPage);
        Assert.Equal(202, Assert.Single(vm.Items).Id);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task LateResponsesAfterDeactivateAndClearSessionDataAreDiscarded()
    {
        var listTcs = new TaskCompletionSource<AuditLogPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var detailTcs = new TaskCompletionSource<AuditLogDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new StubAuditApi
        {
            OnGetLogs = (_, _) => listTcs.Task,
            OnGetDetail = (_, _) => detailTcs.Task
        };

        var vm = new AuditLogViewModel(api);
        var loadTask = vm.LoadAsync(1);
        var detailTask = vm.SelectRowAsync(new AuditLogRowItem(SampleSummary(5)));

        vm.ClearSessionData();

        listTcs.TrySetResult(new AuditLogPageResponse(
            [SampleSummary(99)],
            1, 20, 1, 1,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 30),
            ["DRIVER_UPDATED"],
            ["DRIVER"]));
        detailTcs.TrySetResult(SampleDetail(5));

        await Task.WhenAll(loadTask, detailTask);

        Assert.Empty(vm.Items);
        Assert.Null(vm.SelectedItem);
        Assert.Null(vm.Detail);
        Assert.Equal(0, vm.TotalCount);
        Assert.False(vm.IsLoading);
        Assert.False(vm.IsLoadingDetail);
    }

    [Fact]
    public async Task VietnameseLabelsUtcPlus7FormattingAndErrorHandlingWork()
    {
        var api = new StubAuditApi
        {
            OnGetLogs = (_, _) => throw new AuthenticationApiException("Không thể kết nối máy chủ.")
        };

        var vm = new AuditLogViewModel(api);
        await vm.LoadAsync(1);

        Assert.True(vm.HasError);
        Assert.Equal("Không thể kết nối máy chủ.", vm.ErrorMessage);
        Assert.False(vm.IsLoading);

        var rowAdmin = new AuditLogRowItem(SampleSummary(1, "ADMIN"));
        var rowStaff = new AuditLogRowItem(SampleSummary(2, "STAFF"));
        var rowDriver = new AuditLogRowItem(SampleSummary(3, "DRIVER"));
        var rowSystem = new AuditLogRowItem(SampleSummary(4, "SYSTEM"));
        var rowCustomer = new AuditLogRowItem(SampleSummary(5, "CUSTOMER_EMAIL"));

        Assert.Equal("25/12/2026 07:30:00", rowAdmin.TimestampText);
        Assert.Equal("Quản trị viên (admin)", rowAdmin.ActorDisplay);
        Assert.Equal("Nhân viên (admin)", rowStaff.ActorDisplay);
        Assert.Equal("Tài xế (admin)", rowDriver.ActorDisplay);
        Assert.Equal("Hệ thống", rowSystem.ActorDisplay);
        Assert.Equal("Email khách hàng", rowCustomer.ActorDisplay);
    }

    [Fact]
    public void AuditLogViewPreservesSelectedActionAndEntityFiltersAcrossReload() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var seenQueries = new List<AuditLogQuery>();
        var api = new StubAuditApi
        {
            OnGetLogs = (q, _) =>
            {
                seenQueries.Add(q);
                return Task.FromResult(new AuditLogPageResponse(
                    [SampleSummary(1)],
                    q.Page, 20, 40, 2,
                    new DateOnly(2026, 12, 1),
                    new DateOnly(2026, 12, 30),
                    ["DRIVER_UPDATED", "SETTINGS_UPDATED"],
                    ["DRIVER", "SYSTEM_SETTING"]));
            }
        };

        var view = new AuditLogView(api);
        var window = new System.Windows.Window
        {
            Content = view,
            Width = 1200,
            Height = 760,
            Opacity = 0,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            window.Show();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await view.ViewModel.LoadAsync(1);

            var actionCombo = (ComboBox)view.FindName("ActionCombo");
            var entityCombo = (ComboBox)view.FindName("EntityTypeCombo");
            actionCombo.SelectedValue = "DRIVER_UPDATED";
            entityCombo.SelectedValue = "DRIVER";
            Assert.Equal("DRIVER_UPDATED", view.ViewModel.SelectedAction);
            Assert.Equal("DRIVER", view.ViewModel.SelectedEntityType);

            await view.ViewModel.LoadAsync(2);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            Assert.Equal("DRIVER_UPDATED", view.ViewModel.SelectedAction);
            Assert.Equal("DRIVER", view.ViewModel.SelectedEntityType);
            Assert.Equal("DRIVER_UPDATED", actionCombo.SelectedValue?.ToString());
            Assert.Equal("DRIVER", entityCombo.SelectedValue?.ToString());

            await view.ViewModel.LoadAsync(2);
            Assert.Equal("DRIVER_UPDATED", seenQueries.Last().Action);
            Assert.Equal("DRIVER", seenQueries.Last().EntityType);

            // Narrowing to an empty date window without those options must still preserve the selected filters.
            api.OnGetLogs = (q, _) =>
            {
                seenQueries.Add(q);
                return Task.FromResult(new AuditLogPageResponse(
                    [],
                    1, 20, 0, 1,
                    new DateOnly(2026, 12, 25),
                    new DateOnly(2026, 12, 25),
                    [],
                    []));
            };
            await view.ViewModel.LoadAsync(1);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Equal("DRIVER_UPDATED", view.ViewModel.SelectedAction);
            Assert.Equal("DRIVER", view.ViewModel.SelectedEntityType);
            Assert.Equal("DRIVER_UPDATED", actionCombo.SelectedValue?.ToString());
            Assert.Equal("DRIVER", entityCombo.SelectedValue?.ToString());
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void AuditLogViewRendersMetadataAsReadOnlyPlainTextBox() => TripPlanningWorkflowTests.Sta(() =>
    {
        var view = new AuditLogView(new StubAuditApi());
        var metadataBox = Assert.IsType<TextBox>(view.FindName("MetadataTextBox"));
        Assert.True(metadataBox.IsReadOnly);
        Assert.Equal("Consolas", metadataBox.FontFamily.Source);
        return Task.CompletedTask;
    });
}
