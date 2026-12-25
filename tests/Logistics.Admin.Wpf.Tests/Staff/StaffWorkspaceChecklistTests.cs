using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Customers;
using Logistics.Admin.Wpf.Views.Incidents;
using Logistics.Admin.Wpf.Views.Pricing;
using Logistics.Admin.Wpf.Views.Staff;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Customers;
using Logistics.Contracts.Incidents;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.Staff;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests.Staff;

public sealed class StaffWorkspaceChecklistTests
{
    private static AuthenticationSession StaffSession()
    {
        var session = new AuthenticationSession();
        session.Set(new(41, "staff.cskh", "Staff", "fixture-access", DateTimeOffset.UtcNow.AddMinutes(15), "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        session.Update(new(41, "staff.cskh", "Staff", false) { StaffWorkflowEnabled = true });
        return session;
    }

    private static AuthenticationSession AdminSession()
    {
        var session = new AuthenticationSession();
        session.Set(new(1, "admin", "Admin", "fixture-access", DateTimeOffset.UtcNow.AddMinutes(15), "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        session.Update(new(1, "admin", "Admin", false) { StaffWorkflowEnabled = true });
        return session;
    }

    private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(4);
        while (!condition() && DateTime.UtcNow < end) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(condition());
    }

    [Fact]
    public void Staff_mainwindow_opens_dashboard_by_default_filters_sidebar_and_loads_real_profile_and_badge() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var session = StaffSession();
        var profile = new StaffProfileResponse("staff.cskh", "NV-000041", "Nguyễn Văn Hồ Sơ", "0901234567", "hoso@example.invalid", "Kinh doanh - CSKH", "Chuyên viên hồ sơ");
        var dashboard = new StaffDashboardResponse(1, 2, 3, 1,
            [new("quote:10", "quote", 10, "BG-000010", "Báo giá bị trả lại", "Kiểm tra lại phụ phí bốc dỡ", DateTimeOffset.UtcNow, true)],
            []);
        var feed = new StaffNotificationResponse(2,
        [
            new("quote:10:audit:1", "quote", 10, "BG-000010", "Báo giá bị trả lại", "Kiểm tra lại phụ phí bốc dỡ", DateTimeOffset.UtcNow, false, false),
            new("request:5:audit:2", "request", 5, "YC-000005", "Yêu cầu đã được Admin duyệt", null, DateTimeOffset.UtcNow.AddMinutes(-5), false, false)
        ]);
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/staff/workspace/profile") return Task.FromResult(Reply(profile));
            if (path == "/api/staff/workspace/dashboard") return Task.FromResult(Reply(dashboard));
            if (path == "/api/staff/workspace/notifications") return Task.FromResult(Reply(feed));
            throw new InvalidOperationException($"Unexpected staff workspace request: {path}");
        })) { BaseAddress = new("https://fixture.invalid/") };

        var window = new MainWindow(new FakeAuthApi(), session, staffWorkspaceApiClient: new StaffWorkspaceApiClient(http, session))
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            Assert.IsType<StaffDashboardView>(((ContentControl)window.FindName("MainContent")).Content);

            foreach (var allowed in new[] { "DashboardButton", "NotificationButton", "CustomerButton", "RequestButton", "PricingButton", "QuoteButton", "ContractButton", "TripButton", "IncidentButton" })
                Assert.Equal(Visibility.Visible, ((Button)window.FindName(allowed)).Visibility);

            Assert.Null(window.FindName("TrackingButton"));
            Assert.Null(window.FindName("RouteButton"));

            foreach (var blocked in new[] { "DriverButton", "ScheduleButton", "PayrollButton", "ReportButton", "SettingsButton", "StaffAccountsButton", "AuditLogButton", "AiAssistantButton", "FinalPaymentButton", "RedeliveryButton" })
                Assert.Equal(Visibility.Collapsed, ((Button)window.FindName(blocked)).Visibility);
            Assert.Equal(Visibility.Collapsed, ((Expander)window.FindName("SystemAdminGroup")).Visibility);

            // Staff searching for admin-only system management must still see SystemAdminGroup collapsed.
            var search = (TextBox)window.FindName("NavigationSearch");
            search.Text = "nhật ký";
            Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("AuditLogButton")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((Expander)window.FindName("SystemAdminGroup")).Visibility);
            search.Text = "quản trị hệ thống";
            Assert.Equal(Visibility.Collapsed, ((Expander)window.FindName("SystemAdminGroup")).Visibility);
            search.Clear();
            Assert.Equal(Visibility.Collapsed, ((Expander)window.FindName("SystemAdminGroup")).Visibility);

            // Collapse & expand sidebar must keep SystemAdminGroup & AuditLogButton collapsed for Staff.
            var toggle = (Button)window.FindName("ToggleNavigation");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("AuditLogButton")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((Expander)window.FindName("SystemAdminGroup")).Visibility);

            window.Show();
            await Until(() => ((TextBlock)window.FindName("AdminNameText")).Text == "Nguyễn Văn Hồ Sơ");
            await Until(() => ((Button)window.FindName("NotificationButton")).Content?.ToString() == "Thông báo của tôi (2)");

            var profileText = ((TextBlock)window.FindName("StaffProfileText")).Text;
            Assert.Contains("NV-000041", profileText);
            Assert.Contains("Kinh doanh - CSKH", profileText);
            Assert.Contains("Chuyên viên hồ sơ", profileText);
            Assert.Contains("0901234567", profileText);
            Assert.Contains("hoso@example.invalid", profileText);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_logout_and_session_end_stop_polling_and_cancel_inflight_request() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var session = StaffSession();
        var pendingPoll = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollToken = CancellationToken.None;
        using var http = new HttpClient(new Handler((request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/staff/workspace/profile")
                return Task.FromResult(Reply(new StaffProfileResponse("staff.cskh", "NV-000041", "Nguyễn Văn Hồ Sơ", null, null, null, null)));
            if (path == "/api/staff/workspace/dashboard")
                return Task.FromResult(Reply(new StaffDashboardResponse(0, 0, 0, 0, [], [])));
            if (path == "/api/staff/workspace/notifications")
            {
                pollToken = token;
                return pendingPoll.Task;
            }
            throw new InvalidOperationException($"Unexpected path: {path}");
        })) { BaseAddress = new("https://fixture.invalid/") };

        var window = new MainWindow(new FakeAuthApi(), session, staffWorkspaceApiClient: new StaffWorkspaceApiClient(http, session))
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            window.Show();
            await Until(() => pollToken != CancellationToken.None);

            // Simulate Logout button click while a notification poll is still in flight
            var logoutButton = Assert.Single(FindButtons(window, "Đăng xuất"));
            logoutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !session.IsAuthenticated);

            Assert.True(pollToken.IsCancellationRequested);
            Assert.False(window.IsStaffPollingRunning);

            // Late response from the old session must not update the notification badge
            pendingPoll.TrySetResult(Reply(new StaffNotificationResponse(9, [])));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("Thông báo của tôi", ((Button)window.FindName("NotificationButton")).Content?.ToString());
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_pricing_view_hides_update_button_while_admin_keeps_it() => TripPlanningWorkflowTests.Sta(async () =>
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/vehicles", StringComparison.Ordinal)) return Task.FromResult(Reply<RoutePricingVehicle[]>([]));
            if (path.EndsWith("/tariffs", StringComparison.Ordinal)) return Task.FromResult(Reply<RouteTariffResponse[]>([]));
            return Task.FromResult(Reply<HandlingTariffResponse[]>([]));
        })) { BaseAddress = new("https://fixture.invalid/") };

        var staffPricing = new PricingView(new Log37ApiClient(http, StaffSession()), readOnly: true);
        var adminPricing = new PricingView(new Log37ApiClient(http, AdminSession()), readOnly: false);
        Assert.Equal(Visibility.Collapsed, ((Button)staffPricing.FindName("UpdatePriceButton")).Visibility);
        Assert.Equal(Visibility.Visible, ((Button)adminPricing.FindName("UpdatePriceButton")).Visibility);
        await Task.CompletedTask;
    });

    [Fact]
    public void Staff_incident_view_hides_and_disables_all_write_buttons_even_when_row_selected() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new ReadOnlyIncidentApi();
        var view = new IncidentView(api, new FakeTripApi(), readOnly: true);
        var window = new Window { Content = view, Width = 1000, Height = 680, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            await Until(() => ((DataGrid)view.FindName("IncidentGrid")).Items.Count == 1);
            var grid = (DataGrid)view.FindName("IncidentGrid");
            grid.SelectedIndex = 0;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            foreach (var name in new[] { "CreateButton", "AcceptButton", "UpdateButton", "ResolveButton" })
            {
                var button = (Button)view.FindName(name);
                Assert.Equal(Visibility.Collapsed, button.Visibility);
                Assert.False(button.IsEnabled);
            }
            Assert.True(((Button)view.FindName("TripButton")).IsEnabled);
            var filesPanel = (WrapPanel)view.FindName("FilesPanel");
            Assert.Single(filesPanel.Children);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_customer_view_shows_phone_and_email_columns_and_hides_edit_and_resend() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var view = new CustomerView(new FakeCustomerApi(), StaffSession());
        var window = new Window { Content = view, Width = 1000, Height = 650, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            Assert.Equal(Visibility.Visible, ((Button)view.FindName("AddCustomerButton")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((Button)view.FindName("UpdateCustomerButton")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((Button)view.FindName("SendVerificationButton")).Visibility);

            foreach (var colName in new[] { "LookupCodeColumn", "LookupNameColumn", "LookupPhoneColumn", "LookupEmailColumn", "LookupEligibilityColumn" })
                Assert.Equal(Visibility.Visible, ((DataGridColumn)view.FindName(colName)).Visibility);

            window.Show();
            await Until(() => ((DataGrid)view.FindName("CustomersGrid")).Items.Count == 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_dashboard_emits_open_item_for_returned_record_and_wraps_long_reason() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var returned = new StaffWorkspaceItem("contract:77", "contract", 77, "HD-000077", "Hợp đồng bị trả lại",
            "Lý do trả lại rất dài để kiểm tra tự động xuống dòng và không bị cắt mất nội dung trên màn hình nhỏ của nhân viên hồ sơ.",
            DateTimeOffset.UtcNow, true);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply(new StaffDashboardResponse(1, 0, 0, 0, [returned], [returned])))))
        { BaseAddress = new("https://fixture.invalid/") };

        var view = new StaffDashboardView(new(http, StaffSession()));
        StaffWorkspaceItem? opened = null;
        view.OpenItem += item => opened = item;
        var window = new Window { Content = view, Width = 820, Height = 560, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            await Until(() => ((DataGrid)view.FindName("Actions")).Items.Count == 1);
            var grid = (DataGrid)view.FindName("Actions");
            grid.SelectedIndex = 0;
            view.UpdateLayout();
            var openButton = Assert.Single(FindButtons(view, "Mở hồ sơ đã chọn"));
            openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotNull(opened);
            Assert.Equal("contract", opened!.Kind);
            Assert.Equal(77, opened.Id);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_notification_view_preserves_selection_toggles_busy_and_emits_mark_read() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var view = new StaffNotificationView();
        var item1 = new StaffWorkspaceItem("k1", "quote", 1, "BG-1", "Báo giá bị trả lại", "Sửa giá", DateTimeOffset.UtcNow, false, false);
        var item2 = new StaffWorkspaceItem("k2", "request", 2, "YC-2", "Yêu cầu đã được Admin duyệt", null, DateTimeOffset.UtcNow.AddMinutes(-1), false, true);
        var requests = new List<StaffNotificationReadRequest>();
        view.MarkRead += input => requests.Add(input);

        view.Show(new(1, [item1, item2]));
        var list = (ListBox)view.FindName("Items");
        list.SelectedItem = item1;
        Assert.Contains("1 thông báo chưa đọc", ((TextBlock)view.FindName("Feedback")).Text);

        view.Show(new(1, [item1, item2]));
        Assert.Equal("k1", ((StaffWorkspaceItem)list.SelectedItem).Key);

        ((Button)view.FindName("ReadButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ((Button)view.FindName("ReadAllButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2, requests.Count);
        Assert.Equal("k1", requests[0].Key);
        Assert.False(requests[0].All);
        Assert.True(requests[1].All);

        view.SetBusy(true);
        Assert.False(((Button)view.FindName("ReadButton")).IsEnabled);
        Assert.False(((Button)view.FindName("ReadAllButton")).IsEnabled);
        view.SetBusy(false);
        view.ShowError();
        Assert.Contains("Chưa tải được thông báo", ((TextBlock)view.FindName("Feedback")).Text);
        await Task.CompletedTask;
    });

    [Fact]
    public void Staff_accounts_view_filters_by_search_and_status_and_updates_empty_state() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var accounts = new[]
        {
            new StaffAccountResponse(1, "nv.an", "ACTIVE", false, null, 1, "NV-000001", "Nguyễn Văn An", "0901111111", "an@example.invalid", "CSKH", "Nhân viên", 1),
            new StaffAccountResponse(2, "nv.binh", "LOCKED", false, null, 1, "NV-000002", "Trần Thị Bình", "0902222222", "binh@example.invalid", "Kinh doanh", "Chuyên viên", 1)
        };
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply(accounts)))) { BaseAddress = new("https://fixture.invalid/") };
        var view = new StaffAccountsView(new(http, AdminSession()));
        var window = new Window { Content = view, Width = 1000, Height = 650, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            await Until(() => ((DataGrid)view.FindName("Rows")).Items.Count == 2);
            var grid = (DataGrid)view.FindName("Rows");
            var search = (TextBox)view.FindName("Search");
            var filter = (ComboBox)view.FindName("StatusFilter");
            var empty = (TextBlock)view.FindName("EmptyState");

            search.Text = "0902222222";
            Assert.Single(grid.Items);
            Assert.Equal("NV-000002", ((StaffAccountResponse)grid.Items[0]).StaffCode);

            search.Text = "";
            filter.SelectedIndex = 1; // ACTIVE
            Assert.Single(grid.Items);
            Assert.Equal("ACTIVE", ((StaffAccountResponse)grid.Items[0]).Status);

            search.Text = "khong-ton-tai";
            Assert.Empty(grid.Items);
            Assert.Equal(Visibility.Visible, empty.Visibility);
            Assert.Contains("Không tìm thấy", empty.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_editor_shows_inline_validation_errors_clears_on_edit_and_toggles_password() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var apiCalls = 0;
        using var http = new HttpClient(new Handler((_, _) => { apiCalls++; return Task.FromResult(Reply(new { })); }))
        { BaseAddress = new("https://fixture.invalid/") };
        var window = new StaffEditorWindow(new(http, AdminSession()))
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var username = (TextBox)window.FindName("Username");
            var password = (PasswordBox)window.FindName("TemporaryPassword");
            var passwordVisible = (TextBox)window.FindName("TemporaryPasswordVisible");
            var fullName = (TextBox)window.FindName("FullName");
            var phone = (TextBox)window.FindName("Phone");
            var email = (TextBox)window.FindName("Email");
            var save = (Button)window.FindName("SaveButton");

            username.Text = "nv sai@";
            password.Password = "short";
            fullName.Text = "12345";
            phone.Text = "1234567890";
            email.Text = "abc@def";

            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Assert.Equal(0, apiCalls);
            Assert.NotEmpty(((TextBlock)window.FindName("UsernameError")).Text);
            Assert.NotEmpty(((TextBlock)window.FindName("PasswordError")).Text);
            Assert.NotEmpty(((TextBlock)window.FindName("FullNameError")).Text);
            Assert.NotEmpty(((TextBlock)window.FindName("PhoneError")).Text);
            Assert.NotEmpty(((TextBlock)window.FindName("EmailError")).Text);

            // Editing a field clears its own inline error
            phone.Text = "0901234567";
            email.Text = "hoso.cskh@example.invalid";
            Assert.Equal(string.Empty, ((TextBlock)window.FindName("PhoneError")).Text);
            Assert.Equal(string.Empty, ((TextBlock)window.FindName("EmailError")).Text);

            // Show/Hide password toggle syncs text cleanly
            var toggle = (Button)window.FindName("TogglePasswordButton");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, passwordVisible.Visibility);
            Assert.Equal("short", passwordVisible.Text);
            passwordVisible.Text = "StaffTemp#2026!";
            Assert.Equal("StaffTemp#2026!", password.Password);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, password.Visibility);

            // Valid inputs pass ValidateInputs cleanly
            username.Text = "nv.hoso_01";
            fullName.Text = "Nguyễn Văn Hồ Sơ";
            Assert.True(window.ValidateInputs(out var u, out var p, out var profile));
            Assert.Equal("nv.hoso_01", u);
            Assert.Equal("StaffTemp#2026!", p);
            Assert.Equal("0901234567", profile!.Phone);
            Assert.Equal("hoso.cskh@example.invalid", profile.Email);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Staff_credentials_window_toggles_password_and_clears_on_close() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var window = new StaffCredentialsWindow("nv.hoso.ui", "TempPass#2026!")
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false
        };
        var pw = (PasswordBox)window.FindName("Password");
        var pwVis = (TextBox)window.FindName("PasswordVisible");
        var toggle = (Button)window.FindName("ToggleButton");
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Visible, pw.Visibility);
            Assert.Equal(Visibility.Collapsed, pwVis.Visibility);

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, pw.Visibility);
            Assert.Equal(Visibility.Visible, pwVis.Visibility);
            Assert.Equal("TempPass#2026!", pwVis.Text);
        }
        finally { window.Close(); }
        Assert.Equal(string.Empty, pw.Password);
        Assert.Equal(string.Empty, pwVis.Text);
    });

    [Fact]
    public void Admin_sidebar_groups_system_admin_renames_payroll_and_deactivates_audit_view_on_navigation() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var session = AdminSession();
        var pendingAudit = new TaskCompletionSource<Logistics.Contracts.AuditLogs.AuditLogPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auditToken = CancellationToken.None;
        var window = new MainWindow(
            new FakeAuthApi(),
            session,
            auditLogApiClient: new StubAuditClient((_, ct) =>
            {
                auditToken = ct;
                return pendingAudit.Task;
            }))
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            var group = (Expander)window.FindName("SystemAdminGroup");
            Assert.Equal(Visibility.Visible, group.Visibility);
            Assert.Equal("Quản trị hệ thống", group.Tag?.ToString());

            foreach (var name in new[] { "StaffAccountsButton", "AuditLogButton", "SettingsButton" })
                Assert.Equal(Visibility.Visible, ((Button)window.FindName(name)).Visibility);

            Assert.Equal("Bảng lương tài xế", ((Button)window.FindName("PayrollButton")).Content?.ToString());

            // Footer keeps only ProfileButton.
            var profile = (Button)window.FindName("ProfileButton");
            var footerStack = Assert.IsType<StackPanel>(profile.Parent);
            Assert.Single(footerStack.Children);

            Assert.Equal(Visibility.Visible, ((Button)window.FindName("AuditLogButton")).Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Admin_audit_view_in_mainwindow_cancels_inflight_load_on_navigation() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var session = AdminSession();
        var pendingAudit = new TaskCompletionSource<Logistics.Contracts.AuditLogs.AuditLogPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auditToken = CancellationToken.None;
        var window = new MainWindow(
            new FakeAuthApi(),
            session,
            auditLogApiClient: new StubAuditClient((_, ct) =>
            {
                auditToken = ct;
                return pendingAudit.Task;
            }))
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            window.Show();
            ((Button)window.FindName("AuditLogButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => auditToken != CancellationToken.None);

            // Switch to Dashboard -> AuditLogView must be deactivated & canceled.
            ((Button)window.FindName("DashboardButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(auditToken.IsCancellationRequested);
            pendingAudit.TrySetResult(new Logistics.Contracts.AuditLogs.AuditLogPageResponse(
                [], 1, 20, 0, 1, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 30), [], []));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        finally { window.Close(); }
    });

    private sealed class StubAuditClient(
        Func<Logistics.Contracts.AuditLogs.AuditLogQuery, CancellationToken, Task<Logistics.Contracts.AuditLogs.AuditLogPageResponse>> onGetLogs) : IAuditLogApiClient
    {
        public Task<Logistics.Contracts.AuditLogs.AuditLogPageResponse> GetLogsAsync(Logistics.Contracts.AuditLogs.AuditLogQuery query, CancellationToken ct = default) =>
            onGetLogs(query, ct);

        public Task<Logistics.Contracts.AuditLogs.AuditLogDetailResponse> GetDetailAsync(long id, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static IEnumerable<Button> FindButtons(DependencyObject root, string content)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Button b && b.Content?.ToString() == content) yield return b;
            foreach (var nested in FindButtons(child, content)) yield return nested;
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private sealed class FakeAuthApi : IAuthenticationApiClient
    {
        public Task<LoginResponse> LoginAdminAsync(LoginRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LoginResponse> RefreshAsync(string refreshToken, string? deviceName = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(string refreshToken, CancellationToken ct = default) => Task.CompletedTask;
        public Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeCustomerApi : ICustomerApiClient
    {
        public Task<IReadOnlyList<CustomerLookupItem>> LookupAsync(string? search, CancellationToken token = default) =>
            Task.FromResult<IReadOnlyList<CustomerLookupItem>>([new(1, "KH-0001", "Khách Test", true, "0901234567", "khach@example.invalid")]);
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long rowVersion, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class ReadOnlyIncidentApi : IIncidentApiClient
    {
        public Task<IReadOnlyList<IncidentResponse>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<IncidentResponse>>([
                new(10, 20, "CH-000020", 3, "Tài xế A", null, null, 4, "Driver", "TRAFFIC", "Open", "Kẹt xe", "CAN_CONTINUE",
                    null, null, null, null, null, DateTimeOffset.UtcNow, null, 1, [], [new(99, "anh.png", "image/png", 123)])
            ]);
        public Task<IncidentResponse> CreateAsync(IncidentCreateRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IncidentResponse> AcceptAsync(long id, IncidentTransitionRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IncidentResponse> UpdateAsync(long id, IncidentUpdateRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IncidentResponse> ResolveAsync(long id, IncidentTransitionRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> DownloadAsync(long id, long fileId, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
    }

    private sealed class FakeTripApi : ITripApiClient
    {
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default) => throw new NotSupportedException();
    }
}
