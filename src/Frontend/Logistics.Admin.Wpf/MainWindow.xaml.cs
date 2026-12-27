using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Views.Customers;
using Logistics.Admin.Wpf.Views.RegularCustomers;
using Logistics.Admin.Wpf.Views;
using Logistics.Admin.Wpf.Views.Tracking;
using Logistics.Admin.Wpf.Views.Notifications;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Admin.Wpf.Views.Pricing;
using Logistics.Admin.Wpf.Views.Quotes;
using Logistics.Admin.Wpf.Views.Contracts;

using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Admin.Wpf.Views.Schedules;
using Logistics.Admin.Wpf.Views.Incidents;
using Logistics.Admin.Wpf.Views.Payroll;
using Logistics.Admin.Wpf.Views.Reports;
using Logistics.Admin.Wpf.Views.AuditLogs;
using Logistics.Admin.Wpf.Views.Settings;
using Logistics.Admin.Wpf.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf
{
    public partial class MainWindow : FluentShellWindow
    {
        private readonly IAuthenticationApiClient _authenticationApiClient;
        private readonly IAuthenticationSession _authenticationSession;
        private readonly IDashboardApiClient? _dashboardApiClient;
        private readonly DashboardLiveServices? _dashboardLiveServices;
        private readonly INotificationApiClient? _notificationApiClient;
        private readonly StaffWorkspaceApiClient? _staffWorkspaceApiClient;
        private readonly IAuditLogApiClient? _auditLogApiClient;
        private readonly AdminNotificationBadgeCoordinator? _adminBadgeCoordinator;
        private AuditLogView? _activeAuditLogView;
        private Button? _activeMenu;
        private Dictionary<Expander, bool>? _expandedGroupsBeforeSearch;
        private bool _simulationEnabled;
        private readonly CancellationTokenSource _simulationLifetime = new();
        private readonly DispatcherTimer _simulationCapabilityTimer = new() { Interval = TimeSpan.FromSeconds(15) };
        private readonly EventHandler _simulationTickHandler;
        private bool _capabilityBusy;
        private bool _windowClosed;

        public MainWindow(
            IAuthenticationApiClient authenticationApiClient,
            IAuthenticationSession authenticationSession,
            IDashboardApiClient? dashboardApiClient = null,
            DashboardLiveServices? dashboardLiveServices = null,
            INotificationApiClient? notificationApiClient = null,
            StaffWorkspaceApiClient? staffWorkspaceApiClient = null,
            IAuditLogApiClient? auditLogApiClient = null)
        {
            InitializeComponent();

            _authenticationApiClient = authenticationApiClient;
            _authenticationSession = authenticationSession;
            _dashboardApiClient = dashboardApiClient;
            _dashboardLiveServices = dashboardLiveServices;
            _notificationApiClient = notificationApiClient;
            _staffWorkspaceApiClient = staffWorkspaceApiClient;
            _auditLogApiClient = auditLogApiClient;
            AiAssistantButton.Visibility = authenticationSession.Role == "Admin" ? Visibility.Visible : Visibility.Collapsed;
            Closed += (_, _) => ClearAiAssistant();
            SizeChanged += (_, _) => { if (AiPanelColumn.Width.Value > 0) AiPanelColumn.Width = new GridLength(Math.Min(480, ActualWidth * 0.42)); };
            AdminNameText.Text = authenticationSession.Username ?? "Quản trị viên";
            ProfileAdminNameText.Text = AdminNameText.Text;
            if (WorkspaceAccess.IsStaff(authenticationSession))
                SidebarRoleText.Text = ProfileRoleText.Text = ProfileRoleDetail.Text = "Nhân viên nghiệp vụ";
            AdminInitialsText.Text = GetInitials(AdminNameText.Text);
            ProfileAdminInitialsText.Text = AdminInitialsText.Text;

            if (authenticationSession is AuthenticationSession state)
            {
                state.StaffSessionEnded += StaffSessionEnded;
                Closed += (_, _) => state.StaffSessionEnded -= StaffSessionEnded;
            }
            ApplyNavigationFilter();
            if (WorkspaceAccess.IsStaff(authenticationSession))
            {
                InitializeStaffWorkspace();
                ShowStaffDashboard();
            }
            else
            {
                var inboxClient = Application.Current is App
                    ? App.Services?.GetService<INotificationInboxApiClient>()
                    : null;
                if (inboxClient is not null)
                {
                    _adminBadgeCoordinator = new AdminNotificationBadgeCoordinator(inboxClient, _authenticationSession);
                    _adminBadgeCoordinator.UnreadCountChanged += OnAdminUnreadCountChanged;
                    Loaded += (_, _) => _adminBadgeCoordinator.Start();
                    Closed += (_, _) =>
                    {
                        _adminBadgeCoordinator.UnreadCountChanged -= OnAdminUnreadCountChanged;
                        _adminBadgeCoordinator.Stop();
                    };
                }

                ShowDashboard();
            }
            _simulationTickHandler = async (_, _) =>
            {
                if (_windowClosed || _simulationLifetime.IsCancellationRequested)
                {
                    return;
                }

                await RefreshSimulationCapability();
            };
            Loaded += async (_, _) =>
            {
                if (_windowClosed || _simulationLifetime.IsCancellationRequested)
                {
                    return;
                }

                await RefreshSimulationCapability();
                if (!_windowClosed && !_simulationLifetime.IsCancellationRequested)
                {
                    _simulationCapabilityTimer.Start();
                }
            };
            _simulationCapabilityTimer.Tick += _simulationTickHandler;
            Closed += (_, _) =>
            {
                _windowClosed = true;
                DeactivateAuditLogView(clearSessionData: true);
                _simulationCapabilityTimer.Stop();
                _simulationCapabilityTimer.Tick -= _simulationTickHandler;
                try
                {
                    _simulationLifetime.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                if (!_capabilityBusy)
                {
                    _simulationLifetime.Dispose();
                }
            };
        }

        private bool CanOpen(Button button)
        {
            if (_authenticationSession is null || !_authenticationSession.IsAuthenticated) return false;
            if (button == AuditLogButton) return string.Equals(_authenticationSession.Role, "Admin", StringComparison.OrdinalIgnoreCase);
            if(button==SimulationButton)return _simulationEnabled&&_authenticationSession.Role=="Admin";
            if(button==FinalPaymentButton||button==RedeliveryButton)return _authenticationSession.Role=="Admin";
            if (button == StaffAccountsButton) return !WorkspaceAccess.IsStaff(_authenticationSession) && _authenticationSession.StaffWorkflowEnabled;
            return !WorkspaceAccess.IsStaff(_authenticationSession)
                || button == DashboardButton || button == NotificationButton || button == PricingButton || button == IncidentButton
                || button == CustomerButton || button == RegularCustomerButton || button == RequestButton
                || button == QuoteButton || button == ContractButton || button == TripButton;
        }
        private async Task RefreshSimulationCapability()
        {
            if (_capabilityBusy || _windowClosed)
            {
                return;
            }

            CancellationToken token;
            try
            {
                token = _simulationLifetime.Token;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            _capabilityBusy = true;
            try
            {
                _simulationEnabled = _authenticationSession.IsAuthenticated && _authenticationSession.Role == "Admin"
                    && Application.Current is App
                    && App.Services.GetService<ISimulationMonitoringClient>() is { } api
                    && (await api.CapabilityAsync(token)).Enabled;
            }
            catch
            {
                _simulationEnabled = false;
            }
            finally
            {
                _capabilityBusy = false;
                if (_windowClosed)
                {
                    try
                    {
                        _simulationLifetime.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            if (!_windowClosed && !token.IsCancellationRequested)
            {
                ApplyNavigationFilter();
            }
        }
        private void Redelivery_Click(object sender,RoutedEventArgs e)
        {if(_authenticationSession.Role=="Admin")ShowPage(()=>new RedeliveryView(App.Services.GetRequiredService<ITripApiClient>()),"Quản lý giao bổ sung",RedeliveryButton);}
        private async void Simulation_Click(object sender,RoutedEventArgs e)
        {
            if (_windowClosed || _simulationLifetime.IsCancellationRequested)
            {
                return;
            }

            await RefreshSimulationCapability();
            if (_windowClosed || _simulationLifetime.IsCancellationRequested || !CanOpen(SimulationButton))
            {
                return;
            }
            ShowPage(()=>{
                var view=App.Services.GetRequiredService<SimulationMonitoringView>();
                view.OpenTripRequested+=id=>new TripDetailWindow(App.Services.GetRequiredService<ITripApiClient>(),id,true){Owner=this}.Show();
                return view;
            },"Giám sát mô phỏng",SimulationButton);
        }

        private void StaffSessionEnded(object? sender, EventArgs args) => Dispatcher.BeginInvoke(() =>
        {
            if (_authenticationSession.IsAuthenticated) return;
            DeactivateAuditLogView(clearSessionData: true);
            StopStaffWorkspace();
            if (Application.Current?.MainWindow != this) return;
            MainContent.Content = null;
            OpenLoginAndClose();
        });

        private void StaffAccounts_Click(object sender, RoutedEventArgs e) =>
            ShowPage(() => new Views.Staff.StaffAccountsView(App.Services.GetRequiredService<StaffAccountsApiClient>()),
                "Quản lý nhân viên", StaffAccountsButton);

        private void AuditLog_Click(object sender, RoutedEventArgs e)
        {
            if (!CanOpen(AuditLogButton)) return;
            ShowPage(
                () => new AuditLogView(_auditLogApiClient ?? App.Services.GetRequiredService<IAuditLogApiClient>()),
                "Nhật ký hệ thống",
                AuditLogButton);
        }

        private void DeactivateAuditLogView(bool clearSessionData = false)
        {
            var view = _activeAuditLogView;
            _activeAuditLogView = null;
            if (view is null) return;
            if (clearSessionData)
            {
                view.ClearSessionData();
            }
            else
            {
                view.Deactivate();
            }
        }

        private static string GetInitials(string username)
        {
            var parts = username.Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
            return string.Concat(parts.Take(2).Select(part => char.ToUpperInvariant(part[0])));
        }

        /// <summary>
        /// Hiển thị một trang trong vùng MainContent,
        /// đổi breadcrumb và đánh dấu menu hiện tại.
        /// </summary>
        private void ShowPage(
            Func<UserControl> createPage,
            string title,
            Button activeButton)
        {
            if (!CanOpen(activeButton)) return;
            DeactivateAuditLogView();
            var page = createPage();
            _activeAuditLogView = page as AuditLogView;
            MainContent.Content = page;

            BreadcrumbText.Text =
                $"{(WorkspaceAccess.IsStaff(_authenticationSession) ? "Không gian nghiệp vụ" : "Không gian quản trị")}   /   {title}";

            SetActiveMenu(activeButton);
        }

        private IEnumerable<Button> AllNavigationButtons() =>
            NavigationItems.Children.OfType<Button>()
                .Concat(NavigationItems.Children.OfType<Expander>()
                    .SelectMany(group => ((StackPanel)group.Content).Children.OfType<Button>()));

        private void SetActiveMenu(Button activeButton)
        {
            foreach (var button in AllNavigationButtons())
                button.SetValue(Selector.IsSelectedProperty, false);
            if (_activeMenu is not null)
                _activeMenu.SetValue(Selector.IsSelectedProperty, false);

            _activeMenu = activeButton;
            activeButton.SetValue(Selector.IsSelectedProperty, true);
            RevealActiveMenu();
        }

        private void ToggleNavigation_Click(object sender, RoutedEventArgs e)
        {
            var open = NavigationScroll.Visibility != Visibility.Visible;
            NavigationColumn.Width = new GridLength(open ? 220 : 56);
            NavigationSearch.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            NavigationScroll.Visibility = NavigationSearch.Visibility;
            AdminIdentity.Visibility = NavigationSearch.Visibility;
            var toggleLabel = open ? "Thu menu" : "Bung menu";
            ToggleNavigation.ToolTip = toggleLabel;
            AutomationProperties.SetName(ToggleNavigation, toggleLabel);

            if (!open)
            {
                return;
            }

            ApplyNavigationFilter();
            RevealActiveMenu();
        }

        private void RevealActiveMenu()
        {
            if (NavigationScroll.Visibility != Visibility.Visible || _activeMenu is not { } activeButton)
                return;

            if (activeButton.Visibility != Visibility.Visible)
                NavigationSearch.Clear();

            if (activeButton.Parent is StackPanel { Parent: Expander group })
                group.IsExpanded = true;

            Dispatcher.InvokeAsync(() => activeButton.BringIntoView(), DispatcherPriority.Loaded);
        }

        private void NavigationSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (NavigationItems is not null)
                ApplyNavigationFilter();
        }

        private void ApplyNavigationFilter()
        {
            if (NavigationScroll.Visibility != Visibility.Visible)
            {
                return;
            }
            var query = NormalizeMenuText(NavigationSearch.Text.Trim());
            var isFiltering = query.Length > 0;
            var groups = NavigationItems.Children.OfType<Expander>();
            if (isFiltering && _expandedGroupsBeforeSearch is null)
                _expandedGroupsBeforeSearch = groups.ToDictionary(group => group, group => group.IsExpanded);

            var found = false;
            foreach (var button in NavigationItems.Children.OfType<Button>())
            {
                var matches = CanOpen(button) && MatchesMenu(button.Content, query);
                button.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
                found |= matches;
            }

            foreach (var group in groups)
            {
                var matchesGroup = MatchesMenu(group.Tag, query);
                var buttons = ((StackPanel)group.Content).Children.OfType<Button>();
                var hasMatch = false;
                foreach (var button in buttons)
                {
                    var visible = CanOpen(button) && (matchesGroup || MatchesMenu(button.Content, query));
                    button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    hasMatch |= visible;
                }

                group.Visibility = hasMatch ? Visibility.Visible : Visibility.Collapsed;
                found |= hasMatch;
                if (isFiltering)
                    group.IsExpanded = hasMatch;
                else if (_expandedGroupsBeforeSearch is not null)
                    group.IsExpanded = _expandedGroupsBeforeSearch[group]
                        || buttons.Any(button => button == _activeMenu);
            }

            NavigationEmpty.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
            if (!isFiltering)
                _expandedGroupsBeforeSearch = null;
        }

        private static bool MatchesMenu(object? value, string query) =>
            value is string label && CultureInfo.InvariantCulture.CompareInfo.IndexOf(
                NormalizeMenuText(label), query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

        private static string NormalizeMenuText(string text) => text.Replace('đ', 'd').Replace('Đ', 'D');

        private void ShowDashboard()
        {
            if (WorkspaceAccess.IsStaff(_authenticationSession)) { ShowStaffDashboard(); return; }
            ShowPage(
                () =>
                {
                    var view = new DashboardView(_dashboardApiClient, _dashboardLiveServices);
                    view.OpenTrips += () => Trip_Click(this, new RoutedEventArgs());
                    view.OpenTrip += id => new TripDetailWindow(App.Services.GetRequiredService<ITripApiClient>(), id, true) { Owner = this }.Show();
                    view.CreateRequest += () => new TransportRequestEditorWindow { Owner = this }.ShowDialog();
                    view.OpenRequests += () => { if (CanOpen(RequestButton)) Request_Click(this, new RoutedEventArgs()); };
                    view.OpenQuotes += () => { if (CanOpen(QuoteButton)) Quote_Click(this, new RoutedEventArgs()); };
                    view.OpenContracts += () => { if (CanOpen(ContractButton)) Contract_Click(this, new RoutedEventArgs()); };
                    view.OpenIncidents += () => { if (CanOpen(IncidentButton)) Incident_Click(this, new RoutedEventArgs()); };
                    view.OpenReports += () => { if (CanOpen(ReportButton)) Report_Click(this, new RoutedEventArgs()); };
                    view.OpenNotifications += () => { if (CanOpen(NotificationButton)) Notification_Click(this, new RoutedEventArgs()); };
                    return view;
                },
                "Tổng quan",
                DashboardButton);
        }

        private void Dashboard_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowDashboard();
        }

        private void OnAdminUnreadCountChanged(int count)
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (!WorkspaceAccess.IsStaff(_authenticationSession))
                {
                    NotificationButton.Content = count == 0 ? "Thông báo" : $"Thông báo ({count})";
                }
            });
        }

        private void Notification_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (WorkspaceAccess.IsStaff(_authenticationSession)) { ShowStaffNotifications(); return; }
            ShowPage(
                () =>
                {
                    var inboxClient = App.Services.GetService<INotificationInboxApiClient>();
                    var view = new NotificationView(_notificationApiClient, inboxClient, _adminBadgeCoordinator);
                    view.OpenTrip += id => new TripDetailWindow(App.Services.GetRequiredService<ITripApiClient>(), id, true) { Owner = this }.Show();
                    view.OpenRequests += () => { if (CanOpen(RequestButton)) Request_Click(this, new RoutedEventArgs()); };
                    view.OpenQuotes += () => { if (CanOpen(QuoteButton)) Quote_Click(this, new RoutedEventArgs()); };
                    view.OpenContracts += () => { if (CanOpen(ContractButton)) Contract_Click(this, new RoutedEventArgs()); };
                    view.OpenSchedules += () => { if (CanOpen(ScheduleButton)) Schedule_Click(this, new RoutedEventArgs()); };
                    return view;
                },
                "Thông báo",
                NotificationButton);
        }

        private void Customer_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new CustomerView(),
                "Khách hàng",
                CustomerButton);
        }

        private void RegularCustomer_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new RegularCustomerView(),
                "Khách quen",
                RegularCustomerButton);
        }

        private void Request_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new RequestView(),
                "Yêu cầu vận chuyển",
                RequestButton);
        }

        private void Pricing_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new PricingView(null, null, readOnly: WorkspaceAccess.IsStaff(_authenticationSession)),
                "Bảng giá",
                PricingButton);
        }

        private void Quote_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new QuoteView(),
                "Báo giá",
                QuoteButton);
        }

        private void FinalPayment_Click(object sender,RoutedEventArgs e)
        {
            if(CanOpen(FinalPaymentButton))ShowPage(()=>new FinalPaymentView(),"Quản lý thanh toán",FinalPaymentButton);
        }

        private void Contract_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new ContractView(),
                "Hợp đồng",
                ContractButton);
        }

        private void Trip_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new TripView(),
                "Quản lý chuyến",
                TripButton);
        }

        private void Driver_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new DriverView(),
                "Quản lý tài xế",
                DriverButton);
        }

        private void Schedule_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new ScheduleView(),
                "Lịch làm việc",
                ScheduleButton);
        }

        private void Incident_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new IncidentView(App.Services.GetRequiredService<IIncidentApiClient>(), App.Services.GetRequiredService<ITripApiClient>(), readOnly: WorkspaceAccess.IsStaff(_authenticationSession)),
                "Sự cố & giao lại",
                IncidentButton);
        }

        private void Payroll_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new PayrollView(),
                "Bảng lương tài xế",
                PayrollButton);
        }

        private void Report_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new ReportView(
                    App.Services.GetRequiredService<IReportApiClient>(),
                    App.Services.GetRequiredService<IDriverApiClient>()),
                "Báo cáo thống kê",
                ReportButton);
        }

        private void Settings_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                () => new SettingsView(),
                "Cấu hình hệ thống",
                SettingsButton);
        }
    }
}
