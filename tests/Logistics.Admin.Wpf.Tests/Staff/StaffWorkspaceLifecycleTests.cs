using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Staff;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Tests.Staff;

public sealed class StaffWorkspaceLifecycleTests
{
    [Fact]
    public void Staff_times_show_vietnam_time_and_missing_values_are_explicit()
    {
        var converter = new StaffLocalTimeConverter();
        Assert.Equal("21/12/2026 06:58", converter.Convert(new DateTimeOffset(2026, 12, 20, 23, 58, 0, TimeSpan.Zero), typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("—", converter.Convert(null!, typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static AuthenticationSession Session()
    {
        var session = new AuthenticationSession();
        session.Set(new(41, "fixture-staff", "Staff", "fixture-access", DateTimeOffset.UtcNow.AddMinutes(15), "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        session.Update(new(41, "fixture-staff", "Staff", false) { StaffWorkflowEnabled = true });
        return session;
    }

    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < end) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(condition());
    }

    private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    [Fact]
    public void Staff_editor_fields_and_footer_remain_reachable_at_the_minimum_window_size() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var session = new AuthenticationSession();
        session.Set(new(1, "fixture-admin", "Admin", "fixture-access", DateTimeOffset.UtcNow.AddMinutes(15), "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        using var http = new HttpClient { BaseAddress = new("https://fixture.invalid/") };
        var window = new StaffEditorWindow(new(http, session)) { Width = 430, Height = 450, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.True(((TextBox)window.FindName("FullName")).ActualHeight >= 36);
            Assert.True(((PasswordBox)window.FindName("TemporaryPassword")).ActualHeight >= 36);
            var save = (Button)window.FindName("SaveButton");
            var content = (FrameworkElement)window.Content;
            Assert.True(save.TranslatePoint(new Point(0, save.ActualHeight), content).Y <= content.ActualHeight + 1);
            Assert.True(save.IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_list_keeps_full_codes_readable_and_scrolls_instead_of_squeezing_columns() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var session = new AuthenticationSession();
        session.Set(new(1, "fixture-admin", "Admin", "fixture-access", DateTimeOffset.UtcNow.AddMinutes(15), "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply<StaffAccountResponse[]>([])))) { BaseAddress = new("https://fixture.invalid/") };
        var view = new StaffAccountsView(new(http, session));
        var window = new Window { Width = 1000, Height = 650, Content = view, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var grid = (DataGrid)view.FindName("Rows");
            Assert.True(grid.Columns[0].ActualWidth >= 130);
            Assert.True(grid.Columns[5].ActualWidth >= 220);
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(grid));
            Assert.Equal(Visibility.Visible, ((TextBlock)view.FindName("EmptyState")).Visibility);
            Assert.Equal("0 / 0 tài khoản nhân viên", ((TextBlock)view.FindName("ResultCount")).Text);
            await WorkspaceChoiceFilterAssertions.OpensFromFullSurface((ComboBox)view.FindName("StatusFilter"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Dashboard_reload_after_unload_ignores_old_response_without_unlocking_new_request() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var first = new TaskCompletionSource<HttpResponseMessage>();
        var second = new TaskCompletionSource<HttpResponseMessage>();
        var tokens = new List<CancellationToken>();
        using var http = new HttpClient(new Handler((_, token) => { tokens.Add(token); return tokens.Count == 1 ? first.Task : second.Task; })) { BaseAddress = new("https://fixture.invalid/") };
        var view = new StaffDashboardView(new(http, Session()));
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Assert.Single(tokens);
        Assert.Contains("Đang tải", ((TextBlock)view.FindName("Feedback")).Text);
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Assert.True(tokens[0].IsCancellationRequested);
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Assert.Equal(2, tokens.Count);
        first.SetResult(Reply(new StaffDashboardResponse(99, 0, 0, 0, [], [])));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        ((Button)view.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2, tokens.Count);
        second.SetResult(Reply(new StaffDashboardResponse(4, 0, 0, 0, [], [])));
        await Until(() => ((TextBlock)view.FindName("ReturnedCount")).Text == "4");
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
    });

    [Fact]
    public void Dashboard_network_error_is_safe_and_retry_can_reach_the_empty_state() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var calls = 0;
        using var http = new HttpClient(new Handler((_, _) => ++calls == 1
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("private diagnostic"))
            : Task.FromResult(Reply(new StaffDashboardResponse(0, 0, 0, 0, [], []))))) { BaseAddress = new("https://fixture.invalid/") };
        var view = new StaffDashboardView(new(http, Session()));
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var feedback = (TextBlock)view.FindName("Feedback");
        await Until(() => feedback.Text.Contains("Không tải"));
        Assert.DoesNotContain("private diagnostic", feedback.Text);
        ((Button)view.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => ((TextBlock)view.FindName("ReturnedCount")).Text == "0");
        Assert.Equal(Visibility.Visible, ((TextBlock)view.FindName("EmptyActions")).Visibility);
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
    });

    [Fact]
    public void Poll_timer_does_not_overlap_and_stopping_cancels_pending_work() => TripPlanningWorkflowTests.Sta(async () =>
    {
        using var defaults = new StaffNotificationPolling();
        Assert.Equal(TimeSpan.FromSeconds(30), defaults.Interval);
        using var polling = new StaffNotificationPolling(TimeSpan.FromMilliseconds(20));
        var pending = new TaskCompletionSource();
        var calls = 0;
        var token = CancellationToken.None;
        polling.Start(() => polling.RunAsync(async ct => { calls++; token = ct; await pending.Task; }));
        await Until(() => calls == 1);
        await Task.Delay(100);
        Assert.Equal(1, calls);
        polling.Dispose();
        Assert.False(polling.IsRunning);
        Assert.True(token.IsCancellationRequested);
        pending.SetResult();
        await Task.Delay(80);
        Assert.Equal(1, calls);
        await polling.RunAsync(_ => { calls++; return Task.CompletedTask; });
        Assert.Equal(1, calls);
    });

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
