using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using Logistics.Admin.Wpf.Views.Customers;
using Logistics.Admin.Wpf.Views;
using Logistics.Admin.Wpf.Views.Tracking;
using Logistics.Admin.Wpf.Views.Notifications;
using Logistics.Admin.Wpf.Views.Suppliers;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Admin.Wpf.Views.Pricing;
using Logistics.Admin.Wpf.Views.Quotes;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Admin.Wpf.Views.Dispatch;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Admin.Wpf.Views.Routes;
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Admin.Wpf.Views.Schedules;
using Logistics.Admin.Wpf.Views.Incidents;
using Logistics.Admin.Wpf.Views.Payroll;
using Logistics.Admin.Wpf.Views.Reports;
using Logistics.Admin.Wpf.Views.Settings;
using Logistics.Admin.Wpf.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf
{
    public partial class MainWindow : Window
    {
        private readonly IAuthenticationApiClient _authenticationApiClient;
        private readonly IAuthenticationSession _authenticationSession;

        public MainWindow(
            IAuthenticationApiClient authenticationApiClient,
            IAuthenticationSession authenticationSession)
        {
            InitializeComponent();

            _authenticationApiClient = authenticationApiClient;
            _authenticationSession = authenticationSession;
            AdminNameText.Text = authenticationSession.Username ?? "Quản trị viên";
            ProfileAdminNameText.Text = AdminNameText.Text;
            AdminInitialsText.Text = GetInitials(AdminNameText.Text);
            ProfileAdminInitialsText.Text = AdminInitialsText.Text;

            // Trang mặc định khi mở ứng dụng.
            ShowDashboard();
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
            UserControl page,
            string title,
            Button activeButton)
        {
            MainContent.Content = page;

            BreadcrumbText.Text =
                $"Không gian quản trị   /   {title}";

            SetActiveMenu(activeButton);
        }

        /// <summary>
        /// Đưa tất cả menu về style mặc định,
        /// sau đó tô xanh menu đang được chọn.
        /// </summary>
        private void SetActiveMenu(Button activeButton)
        {
            Button[] menuButtons =
            {
                DashboardButton,
                TrackingButton,
                NotificationButton,

                CustomerButton,
                SupplierButton,
                RequestButton,
                PricingButton,
                QuoteButton,
                ContractButton,

                DispatchButton,
                TripButton,
                RouteButton,
                DriverButton,
                ScheduleButton,
                IncidentButton,

                PayrollButton,
                ReportButton,
                SettingsButton
            };

            foreach (Button button in menuButtons)
            {
                // Xóa local value để Button quay về SidebarButtonStyle.
                button.ClearValue(Control.BackgroundProperty);
                button.ClearValue(Control.ForegroundProperty);
                button.ClearValue(Control.FontWeightProperty);
            }

            // Nền xanh nhạt cho menu hiện tại.
            activeButton.Background =
                new SolidColorBrush(
                    Color.FromRgb(237, 243, 255));

            // Dùng PrimaryBrush hiện có trong ResourceDictionary.
            if (TryFindResource("PrimaryBrush") is Brush primaryBrush)
            {
                activeButton.Foreground = primaryBrush;
            }
            else
            {
                // Fallback nếu resource chưa tồn tại.
                activeButton.Foreground =
                    new SolidColorBrush(
                        Color.FromRgb(37, 99, 235));
            }

            activeButton.FontWeight =
                FontWeights.SemiBold;

            // Nếu menu nằm thấp trong sidebar thì tự đưa nó vào vùng nhìn thấy.
            activeButton.BringIntoView();
        }

        private void ShowDashboard()
        {
            ShowPage(
                new DashboardView(),
                "Dashboard",
                DashboardButton);
        }

        private void Dashboard_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowDashboard();
        }

        private void Tracking_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                App.Services.GetRequiredService<TrackingView>(),
                "Theo dõi trực tiếp",
                TrackingButton);
        }

        private void Notification_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new NotificationView(),
                "Thông báo",
                NotificationButton);
        }

        private void Customer_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new CustomerView(),
                "Customer",
                CustomerButton);
        }

        private void Supplier_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new SupplierView(),
                "Nhà cung cấp",
                SupplierButton);
        }

        private void Request_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new RequestView(),
                "Yêu cầu vận chuyển",
                RequestButton);
        }

        private void Pricing_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new PricingView(),
                "Bảng giá",
                PricingButton);
        }

        private void Quote_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new QuoteView(),
                "Báo giá",
                QuoteButton);
        }

        private void Contract_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new ContractView(),
                "Hợp đồng",
                ContractButton);
        }

        private void Dispatch_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new DispatchView(),
                "Điều phối thông minh",
                DispatchButton);
        }

        private void Trip_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new TripView(),
                "Quản lý chuyến",
                TripButton);
        }

        private void Route_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new RouteView(),
                "Tuyến đường",
                RouteButton);
        }

        private void Driver_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new DriverView(),
                "Quản lý Driver",
                DriverButton);
        }

        private void Schedule_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new ScheduleView(),
                "Lịch làm việc",
                ScheduleButton);
        }

        private void Incident_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new IncidentView(),
                "Sự cố & giao lại",
                IncidentButton);
        }

        private void Payroll_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new PayrollView(),
                "Bảng lương",
                PayrollButton);
        }

        private void Report_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new ReportView(),
                "Báo cáo thống kê",
                ReportButton);
        }

        private void Settings_Click(
            object sender,
            RoutedEventArgs e)
        {
            ShowPage(
                new SettingsView(),
                "Cấu hình hệ thống",
                SettingsButton);
        }
    }
}
