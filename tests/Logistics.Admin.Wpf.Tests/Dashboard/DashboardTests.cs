using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Xml.Linq;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Dashboard;
using Logistics.Contracts.Realtime;
using Logistics.Admin.Wpf.Services.Maps;
using Microsoft.Web.WebView2.Wpf;

namespace Logistics.Admin.Wpf.Tests;

public sealed class DashboardTests
{
    private static readonly DashboardOperationsResponse Snapshot = new(new(2026, 12, 11),
        DateTimeOffset.Parse("2026-12-11T01:00:00Z"), 105, 2, 5, 1,
        [new(21, "TRIP-21", "Khách thật từ API fixture", "Driver fixture", "Paused", 3, 4, 1)]);
    private sealed class Api : IDashboardApiClient
    {
        public int Calls;
        public CancellationToken LastToken;
        public Func<CancellationToken, Task<DashboardOperationsResponse>> Read = _ => Task.FromResult(Snapshot);
        public Task<DashboardOperationsResponse> ReadAsync(CancellationToken cancellationToken = default)
        { Calls++; LastToken = cancellationToken; return Read(cancellationToken); }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    private static IAuthenticationSession Session()
    {
        var session = (IAuthenticationSession)Activator.CreateInstance(typeof(IDashboardApiClient).Assembly
            .GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        session.Set(new LoginResponse(1, "admin-fixture", "Admin", "fixture-token", DateTimeOffset.UtcNow.AddMinutes(10), null, null, false));
        return session;
    }

    [Fact]
    public async Task ClientUsesAuthenticatedGetAndKeepsConfiguredApiBasePath()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/base/api/dashboard/operations", request.RequestUri!.AbsolutePath);
            Assert.Equal("fixture-token", request.Headers.Authorization?.Parameter);
            Assert.Null(request.Content);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Snapshot) });
        })) { BaseAddress = new("https://fixture.invalid/base/") };
        var result = await new DashboardApiClient(http, Session()).ReadAsync();
        Assert.Equal(105, result.TripsToday);
        Assert.Equal("TRIP-21", Assert.Single(result.Trips).TripCode);
    }

    [Theory]
    [InlineData(401)] [InlineData(403)] [InlineData(503)]
    public async Task ClientSurfacesFailureWithoutDisplayingRawServerDetails(int status)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = JsonContent.Create(new { detail = "private-database-details" }) }))) { BaseAddress = new("https://fixture.invalid/") };
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => new DashboardApiClient(http, Session()).ReadAsync());
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.DoesNotContain("private-database-details", error.Message);
    }

    [Fact]
    public async Task ClientDistinguishesCallerCancellationFromTimeout()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new TaskCanceledException())) { BaseAddress = new("https://fixture.invalid/") };
        var api = new DashboardApiClient(http, Session());
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => api.ReadAsync());
        Assert.True(error.IsTimeout);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.ReadAsync(cancellation.Token));
    }

    [Fact]
    public async Task ClientRejectsMalformedJson()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("not-json", System.Text.Encoding.UTF8, "application/json") }))) { BaseAddress = new("https://fixture.invalid/") };
        await Assert.ThrowsAsync<AuthenticationApiException>(() => new DashboardApiClient(http, Session()).ReadAsync());
    }

    [Fact]
    public void ViewModelReplacesOnlyLiveCardsAndNeverShowsDemonstrationTrips() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var vm = new DashboardViewModel(new Api());
        Assert.Equal("—", vm.Stats[0].Value);
        Assert.Equal("—", vm.Stats[2].Value);
        Assert.Empty(vm.Trips);
        await vm.RefreshAsync();
        Assert.Equal("105", vm.Stats[0].Value);
        Assert.Equal("2 / 5", vm.Stats[2].Value);
        Assert.Equal("11/12/2026", vm.DateDisplay);
        Assert.Equal("—", vm.Stats[1].Value);
        Assert.Equal("—", vm.Stats[3].Value);
        Assert.All(vm.Stats, s => Assert.DoesNotContain("mẫu", s.Title));
        var row = Assert.Single(vm.Trips);
        Assert.Equal("Khách thật từ API fixture", row.CustomerName);
        Assert.Equal("Tạm dừng", row.Status);
        Assert.Equal(75, row.ProgressValue);
        Assert.Contains("1 bỏ qua", row.Progress);
    });

    [Fact]
    public void ViewModelDistinguishesAnEmptySnapshotFromFailedLoadingAndStaleData() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new Api { Read = _ => throw new HttpRequestException() };
        var vm = new DashboardViewModel(api);
        await vm.RefreshAsync();
        Assert.False(vm.HasSnapshot);
        Assert.Equal("—", vm.Stats[0].Value);
        Assert.Empty(vm.Trips);
        api.Read = _ => Task.FromResult(Snapshot);
        await vm.RefreshAsync();
        api.Read = _ => throw new HttpRequestException();
        await vm.RefreshAsync();
        Assert.Equal("105", vm.Stats[0].Value);
        Assert.Single(vm.Trips);
        Assert.Contains("dữ liệu cũ", vm.DataStatus);
        api.Read = _ => Task.FromResult(Snapshot with { TripsToday = 0, WorkingDrivers = 0, ActiveDrivers = 0, OperatingTrips = 0, Trips = [] });
        await vm.RefreshAsync();
        Assert.Equal("0", vm.Stats[0].Value);
        Assert.Equal("0 / 0", vm.Stats[2].Value);
        Assert.Empty(vm.Trips);
        Assert.Contains("Không có chuyến", vm.TripsSummary);
        Assert.DoesNotContain("dữ liệu cũ", vm.DataStatus);
        Assert.Equal(0, new DashboardTripRow(Snapshot.Trips[0] with { TotalStops = 0, ProcessedStops = 0, SkippedStops = 0 }).ProgressValue);
    });

    [Fact]
    public void CancelledLoadCannotPublishLateDataAndConcurrentRefreshDoesNotDuplicateRequests() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var completion = new TaskCompletionSource<DashboardOperationsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api { Read = _ => completion.Task };
        var vm = new DashboardViewModel(api);
        using var lifetime = new CancellationTokenSource();
        var pending = vm.RefreshAsync(lifetime.Token);
        await vm.RefreshAsync();
        Assert.Equal(1, api.Calls);
        Assert.False(vm.CanReload);
        lifetime.Cancel();
        completion.SetResult(Snapshot);
        await pending;
        Assert.False(vm.HasSnapshot);
        Assert.Empty(vm.Trips);
        Assert.True(vm.CanReload);
    });

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void ReturningToViewStartsANewReadAndIgnoresAnOlderResponse(bool failedOldRequest) => TripPlanningWorkflowTests.Sta(async () =>
    {
        var old = new TaskCompletionSource<DashboardOperationsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api { Read = _ => old.Task };
        var vm = new DashboardViewModel(api);
        var pending = vm.RefreshAsync();
        vm.Deactivate();
        api.Read = _ => Task.FromResult(Snapshot with { TripsToday = 7 });
        await vm.RefreshAsync();
        if (failedOldRequest) old.SetException(new HttpRequestException());
        else old.SetResult(Snapshot);
        await pending;
        Assert.Equal(2, api.Calls);
        Assert.Equal("7", vm.Stats[0].Value);
        Assert.True(vm.CanReload);
    });

    private static DashboardOperationsResponse CompleteSnapshot()
    {
        var now = Snapshot.GeneratedAt;
        return Snapshot with { Insights = new DashboardInsightsResponse(250000m, 0, 3, 4, 2,
            Enumerable.Range(0, 7).Select(i => new DashboardDailyValue(Snapshot.Date.AddDays(i - 6), i == 6 ? 250000 : 0)).ToArray(),
            [new("StaleGps", "1 chuyến có GPS đã cũ", "GPS quá 90 giây.", 1, 21)],
            [new(21, "TRIP-21", 5, "Driver fixture", now.AddHours(-1), new(1, 10, 106, now.AddSeconds(-10), false))]) { CustomerOnTimePercentage = 75m } };
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private static DriverLocationUpdated Location(DateTimeOffset now, long id = 2, long driver = 5,
        decimal latitude = 11, bool simulated = false) => new(id, 21, driver, latitude, 107, null, now, simulated);

    [Fact]
    public void AllCardsChartAlertsAndMapUseTheSameRealSnapshot() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var data = CompleteSnapshot();
        var vm = new DashboardViewModel(new Api { Read = _ => Task.FromResult(data) }, new Clock(data.GeneratedAt));
        await vm.RefreshAsync();
        Assert.Equal("250.000 đ", vm.Stats[1].Value); Assert.Equal("75%", vm.Stats[3].Value);
        Assert.Contains("3/4", vm.Stats[3].SubValue); Assert.Contains("2 thiếu", vm.Stats[3].SubValue);
        Assert.Equal(7, vm.ChartDays.Count); Assert.Equal(7, vm.RevenueChartPoints.Count);
        Assert.Equal(160, vm.RevenueChartPoints[0].Y); Assert.Equal(20, vm.RevenueChartPoints[^1].Y);
        Assert.Single(vm.Alerts); var point = Assert.Single(vm.MapSnapshot.Points);
        Assert.Equal(10, point.Latitude); Assert.Equal("GPS thiết bị", point.Source);
        Assert.DoesNotContain("mẫu", string.Join(" ", vm.Stats.Select(s => s.Title + s.SubValue)));
        Assert.Contains("1 / 1", vm.PositionSummary);
    });

    [Fact]
    public void MissingEvidenceAndEmptyDenominatorRemainUnavailableRatherThanZeroOrPerfect() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var data = CompleteSnapshot();
        var insight = data.Insights! with { CompletedValueToday = null, FinanceExcluded = 2,
            OnTimeDeliveries = 0, EvaluatedDeliveries = 0, ExcludedDeliveries = 3, CustomerOnTimePercentage = null,
            DailyValues = data.Insights!.DailyValues.Select(d => d with { Amount = 0 }).ToArray(), Alerts = [], LiveTrips = [] };
        var vm = new DashboardViewModel(new Api { Read = _ => Task.FromResult(data with { Insights = insight }) });
        await vm.RefreshAsync();
        Assert.Equal("—", vm.Stats[1].Value); Assert.Equal("—", vm.Stats[3].Value);
        Assert.Contains("2 hồ sơ", vm.ChartStatus); Assert.Contains("3 thiếu", vm.Stats[3].SubValue);
        Assert.All(vm.RevenueChartPoints, p => Assert.Equal(160, p.Y));
        Assert.Empty(vm.Alerts); Assert.Empty(vm.LiveTrips); Assert.Empty(vm.MapSnapshot.Points);
        Assert.Contains("Không có cảnh báo", vm.AlertsMessage);
    });

    [Fact]
    public void RealtimeRejectsWrongDriverOldDuplicateFutureAndInvalidGpsAndLabelsSimulation() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var data = CompleteSnapshot(); var clock = new Clock(data.GeneratedAt);
        var vm = new DashboardViewModel(new Api { Read = _ => Task.FromResult(data) }, clock);
        await vm.RefreshAsync();
        Assert.False(vm.ApplyLocation(Location(clock.Now, driver: 99)));
        Assert.False(vm.ApplyLocation(Location(clock.Now.AddHours(-2))));
        Assert.False(vm.ApplyLocation(Location(clock.Now.AddSeconds(1))));
        Assert.False(vm.ApplyLocation(Location(clock.Now, latitude: 91)));
        Assert.False(vm.ApplyLocation(Location(clock.Now.AddSeconds(-10), id: 1)));
        Assert.True(vm.ApplyLocation(Location(clock.Now, simulated: true)));
        Assert.False(vm.ApplyLocation(Location(clock.Now)));
        Assert.Equal("GPS mô phỏng", vm.LiveTrips[0].SourceLabel);
        Assert.False(vm.LiveTrips[0].IsStale);
        clock.Now = clock.Now.AddSeconds(91); vm.UpdateAges();
        Assert.True(vm.LiveTrips[0].IsStale); Assert.Equal("Vị trí cũ", vm.MapSnapshot.Points[0].Area);
        vm.Deactivate(); Assert.False(vm.ApplyLocation(Location(clock.Now, id: 3)));
    });

    [Fact]
    public void RealtimePositionArrivingDuringHttpReadIsNotRolledBackByOlderSnapshot() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var data = CompleteSnapshot(); var clock = new Clock(data.GeneratedAt);
        var api = new Api { Read = _ => Task.FromResult(data) };
        var vm = new DashboardViewModel(api, clock); await vm.RefreshAsync();
        var pending = new TaskCompletionSource<DashboardOperationsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Read = _ => pending.Task; var load = vm.RefreshAsync();
        Assert.True(vm.ApplyLocation(Location(clock.Now)));
        pending.SetResult(data); await load;
        Assert.Equal(2, vm.LiveTrips[0].Source.Position!.LocationId);
        var oldGps = data.Insights!.LiveTrips[0].Position;
        api.Read = _ => Task.FromResult(data with { Insights = data.Insights with {
            LiveTrips = [data.Insights.LiveTrips[0] with { DriverId = 99, Position = null }] } });
        await vm.RefreshAsync(); Assert.Null(vm.LiveTrips[0].Source.Position);
        Assert.Empty(vm.MapSnapshot.Points); Assert.NotNull(oldGps);
    });

    [Fact]
    public void RefreshFailureKeepsAllPreviousInsightsAndRemovingTripDropsItsMarker() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var data = CompleteSnapshot(); var api = new Api { Read = _ => Task.FromResult(data) };
        var vm = new DashboardViewModel(api); await vm.RefreshAsync();
        api.Read = _ => throw new HttpRequestException("private-details"); await vm.RefreshAsync();
        Assert.Equal("250.000 đ", vm.Stats[1].Value); Assert.Equal("75%", vm.Stats[3].Value);
        Assert.Single(vm.LiveTrips); Assert.Single(vm.Alerts); Assert.Equal(7, vm.ChartDays.Count);
        Assert.DoesNotContain("private-details", vm.DataStatus);
        api.Read = _ => Task.FromResult(data with { OperatingTrips = 0, Trips = [], Insights = data.Insights! with { LiveTrips = [] } });
        await vm.RefreshAsync(); Assert.Empty(vm.MapSnapshot.Points); Assert.Empty(vm.LiveTrips);
    });

    private sealed class RealtimeFixture : IDashboardRealtimeClient
    {
        public event Action<DriverLocationUpdated>? LocationReceived { add { } remove { } }
        public event Action<TripStatusUpdated>? StatusReceived { add { } remove { } }
        public event Action<string>? ConnectionChanged { add { } remove { } }
        public Task MonitorAsync(IEnumerable<long> tripIds, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [DashboardOffscreenFact]
    public void ActualDashboardDefersMapAndCompositionTemplateDoesNotCrash() => TripPlanningWorkflowTests.Sta(async () =>
    {
        // The reported failure happened in OnApplyTemplate, before any browser navigation.
        // Exercise that real WPF/WinRT path with no API, database, provider key, or WebView2 network startup.
        _ = System.Reflection.Assembly.Load("Wpf.Ui");
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Logistics.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var document = XDocument.Load(Path.Combine(directory.FullName, "src/Frontend/Logistics.Admin.Wpf/App.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = new XElement(document.Root!.Element(presentation + "Application.Resources")!.Element(presentation + "ResourceDictionary")!);
        resources.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        resources.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString(), new ParserContext
            { BaseUri = new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/App.xaml") });
        var full = CompleteSnapshot();
        var api = new Api { Read = _ => Task.FromResult(full with { Insights = full.Insights! with { LiveTrips = [] } }) };
        var optionsRead = 0;
        var view = new DashboardView(api, new DashboardLiveServices(() =>
        {
            optionsRead++;
            // Host validation deliberately stops before CoreWebView2Environment/network is started.
            return new MapTileOptions("https://fixture.invalid/{z}/{x}/{y}?key={apiKey}", "Logistics-fixture", "Fixture", "https://fixture.invalid", 19);
        }, () => new RealtimeFixture()));
        var shell = new Grid();
        shell.ColumnDefinitions.Add(new ColumnDefinition());
        var assistantColumn = new ColumnDefinition { Width = new GridLength(0) };
        shell.ColumnDefinitions.Add(assistantColumn);
        shell.Children.Add(view);
        var assistant = new Border { Background = System.Windows.Media.Brushes.White, Child = new TextBlock { Text = "AI panel layout fixture" } };
        Grid.SetColumn(assistant, 1); shell.Children.Add(assistant);
        var window = new Window { Content = shell, Width = 1040, Height = 700, Left = -30000, Top = -30000,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show(); await RedeliveryWorkflowTests.Idle();
            var host = (ContentControl)view.FindName("LiveMapHost");
            var liveTrips = (ScrollViewer)view.FindName("LiveTripsScroll");
            Assert.True(Logistics.Admin.Wpf.Controls.NestedScrollBehavior.GetForwardWheel(liveTrips));
            Assert.True(((DashboardViewModel)view.DataContext).HasSnapshot);
            Assert.Null(host.Content); Assert.Equal(0, optionsRead);
            Assert.Contains("Chưa có vị trí GPS", ((TextBlock)view.FindName("MapStatus")).Text);
            api.Read = _ => Task.FromResult(full);
            RedeliveryWorkflowTests.Click(view, "Làm mới"); await RedeliveryWorkflowTests.Idle();
            var browser = Assert.IsType<WebView2CompositionControl>(host.Content);
            Assert.Equal(1, optionsRead);
            Assert.NotNull(browser.Template);
            Assert.NotNull(System.Reflection.Assembly.Load("Microsoft.Windows.SDK.NET"));
            browser.ApplyTemplate(); browser.Measure(new Size(320, 180)); browser.Arrange(new Rect(0, 0, 320, 180));
            window.UpdateLayout(); await RedeliveryWorkflowTests.Idle();
            Assert.Null(browser.CoreWebView2); // No actual browser/provider traffic was used.
            Assert.True(host.ClipToBounds);
            Assert.Contains("Chưa cấu hình nền bản đồ", ((TextBlock)view.FindName("MapStatus")).Text);
            foreach (var width in new[] { 1000, 1280, 1600 })
            {
                window.Width = width;
                assistantColumn.Width = new GridLength(Math.Min(480, width * 0.42)); window.UpdateLayout(); await RedeliveryWorkflowTests.Idle();
                Assert.True(browser.ActualWidth >= 1 && browser.ActualHeight >= 160,
                    $"AI open leaves map at {browser.ActualWidth} x {browser.ActualHeight}.");
                Assert.InRange(liveTrips.ActualHeight, 125, 171);
                assistantColumn.Width = new GridLength(0); window.UpdateLayout(); await RedeliveryWorkflowTests.Idle();
            }
            window.Content = null; await RedeliveryWorkflowTests.Idle(); Assert.Null(host.Content);
        }
        finally { window.Close(); app.Shutdown(); }
    });

    // Run separately in a fresh process: this test owns its WPF Application, with no production startup.
    [DashboardOffscreenFact]
    public void ActualDashboardLoadsRefreshesAndCancelsWhenNavigatedAway() => TripPlanningWorkflowTests.Sta(async () =>
    {
        _ = System.Reflection.Assembly.Load("Wpf.Ui");
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Logistics.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var document = XDocument.Load(Path.Combine(directory.FullName, "src/Frontend/Logistics.Admin.Wpf/App.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = new XElement(document.Root!.Element(presentation + "Application.Resources")!.Element(presentation + "ResourceDictionary")!);
        resources.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        resources.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString(), new ParserContext
            { BaseUri = new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/App.xaml") });
        var api = new Api();
        var view = new DashboardView(api);
        var window = new Window { Content = view, Width = 1500, Height = 900, Left = -30000, Top = -30000,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            await RedeliveryWorkflowTests.Idle();
            Assert.True(((DashboardViewModel)view.DataContext).HasSnapshot);
            Assert.Equal(1, api.Calls);
            RedeliveryWorkflowTests.Click(view, "Làm mới");
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(2, api.Calls);
            var oldToken = api.LastToken;
            window.Content = null;
            await RedeliveryWorkflowTests.Idle();
            Assert.True(oldToken.IsCancellationRequested);
            window.Content = view;
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(3, api.Calls);
        }
        finally { window.Close(); app.Shutdown(); }
    });
}

public sealed class DashboardOffscreenFactAttribute : FactAttribute
{
    public DashboardOffscreenFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_DASHBOARD_UI_TEST") != "1")
            Skip = "Run offscreen in a separate test process with fixture API and no production startup.";
    }
}
