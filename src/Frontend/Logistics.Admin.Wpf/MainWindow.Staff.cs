using System.Windows;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Staff;
using Logistics.Contracts.Staff;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf;

public partial class MainWindow
{
    private readonly StaffNotificationPolling staffPolling = new();
    private bool staffOpening;
    private StaffNotificationResponse? staffFeed;
    private StaffWorkspaceApiClient StaffApi => _staffWorkspaceApiClient ?? App.Services.GetRequiredService<StaffWorkspaceApiClient>();

    private void InitializeStaffWorkspace()
    {
        ProfileHeading.Text = "Hồ sơ nhân viên";
        ProfileButton.ToolTip = "Hồ sơ nhân viên";
        System.Windows.Automation.AutomationProperties.SetName(ProfileButton, "Hồ sơ nhân viên");
        ProfileInfoLabel.Text = "Hồ sơ nhân viên";
        DashboardButton.Content = "Tổng quan việc của tôi";
        NotificationButton.Content = "Thông báo của tôi";
        Loaded += async (_, _) => { await LoadStaffProfile(); await PollStaff(); staffPolling.Start(() => PollStaff()); };
        Closed += (_, _) => StopStaffWorkspace();
    }

    internal bool IsStaffPollingRunning => staffPolling.IsRunning;

    private void StopStaffWorkspace()
    {
        staffPolling.Dispose();
        staffFeed = null;
    }

    private async Task LoadStaffProfile()
    {
        try
        {
            var profile = await StaffApi.ProfileAsync(staffPolling.Token);
            if (staffPolling.Token.IsCancellationRequested) return;
            AdminNameText.Text = ProfileAdminNameText.Text = profile.FullName ?? profile.Username;
            AdminInitialsText.Text = ProfileAdminInitialsText.Text = GetInitials(AdminNameText.Text);
            var code = profile.StaffCode ?? "Chưa cập nhật";
            var dept = profile.Department ?? "Chưa cập nhật";
            var title = profile.JobTitle ?? "Chưa cập nhật";
            var phone = profile.Phone ?? "Chưa cập nhật";
            var email = profile.Email ?? "Chưa cập nhật";
            StaffProfileText.Text = $"Mã nhân viên: {code}\nBộ phận: {dept}\nChức danh: {title}\nSố điện thoại: {phone}\nEmail: {email}";
            StaffCodeValue.Text = code;
            StaffDepartmentValue.Text = dept;
            StaffJobTitleValue.Text = title;
            StaffPhoneValue.Text = phone;
            StaffEmailValue.Text = email;
            StaffProfileText.Visibility = Visibility.Collapsed;
            StaffProfileGrid.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            StaffProfileGrid.Visibility = Visibility.Collapsed;
            StaffProfileText.Text = "Chưa tải được hồ sơ nhân viên. Mở lại ứng dụng để thử lại.";
            StaffProfileText.Visibility = Visibility.Visible;
        }
    }

    private async Task PollStaff(StaffNotificationReadRequest? input = null) => await staffPolling.RunAsync(async token =>
    {
        if (!_authenticationSession.IsAuthenticated) return;
        var visible = MainContent.Content as StaffNotificationView;
        visible?.SetBusy(true);
        try
        {
            var feed = input is null ? await StaffApi.NotificationsAsync(token) : await StaffApi.ReadAsync(input, token);
            if (token.IsCancellationRequested) return;
            staffFeed = feed;
            NotificationButton.Content = feed.UnreadCount == 0 ? "Thông báo của tôi" : $"Thông báo của tôi ({feed.UnreadCount})";
            (MainContent.Content as StaffNotificationView)?.Show(feed);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { (MainContent.Content as StaffNotificationView)?.ShowError(); }
        finally { visible?.SetBusy(false); }
    });

    private void ShowStaffDashboard()
    {
        var view = new StaffDashboardView(StaffApi);
        view.OpenItem += async item => await OpenStaffItem(item);
        view.Create += kind =>
        {
            if (kind == "customer") new Views.Customers.CreateCustomerWindow { Owner = this }.ShowDialog();
            else if (kind == "request") new Views.Requests.TransportRequestEditorWindow { Owner = this }.ShowDialog();
            else new Views.Quotes.QuotationEditorWindow(new QuotationEditorViewModel(App.Services.GetRequiredService<IQuotationApiClient>())) { Owner = this }.ShowDialog();
        };
        ShowPage(() => view, "Tổng quan việc của tôi", DashboardButton);
    }

    private void ShowStaffNotifications()
    {
        var view = new StaffNotificationView();
        view.Reload += async () => await PollStaff();
        view.MarkRead += async input => await PollStaff(input);
        ShowPage(() => view, "Thông báo của tôi", NotificationButton);
        if (staffFeed is not null) view.Show(staffFeed);
        _ = PollStaff();
    }

    private async Task OpenStaffItem(StaffWorkspaceItem item)
    {
        if (staffOpening || staffPolling.Token.IsCancellationRequested) return;
        staffOpening = true;
        try
        {
            // Reload the source immediately before opening; editor/service also recheck at write time.
            if (item.Kind == "request")
            {
                var detail = await App.Services.GetRequiredService<ITransportRequestApiClient>().GetByIdAsync(item.Id);
                if (detail.Request.Status is not ("Draft" or "Rejected" or "DRAFT" or "REJECTED")) throw new InvalidOperationException();
                new Views.Requests.TransportRequestEditorWindow(item.Id) { Owner = this }.ShowDialog();
            }
            else if (item.Kind == "quote")
            {
                var api = App.Services.GetRequiredService<IQuotationApiClient>();
                var detail = await api.GetByIdAsync(item.Id);
                if (!string.Equals(detail.Quotation.Status, "Draft", StringComparison.OrdinalIgnoreCase) || !WorkspaceAccess.CanEdit(_authenticationSession, detail.Quotation.InternalReview)) throw new InvalidOperationException();
                var model = new QuotationEditorViewModel(api, detail);
                new Views.Quotes.QuotationEditorWindow(model) { Owner = this }.ShowDialog();
            }
            else if (item.Kind == "contract")
            {
                var model = new ContractEditorViewModel(App.Services.GetRequiredService<IContractApiClient>(), session: _authenticationSession);
                await model.LoadAsync(item.Id);
                if (!model.CanEdit) throw new InvalidOperationException();
                new Views.Contracts.ContractEditorWindow(model) { Owner = this }.ShowDialog();
            }
        }
        catch (Exception) { MessageBox.Show(this, "Hồ sơ đã thay đổi hoặc chưa thể mở để sửa. Danh sách sẽ được tải lại.", "Cập nhật hồ sơ"); }
        staffOpening = false;
        if (!staffPolling.Token.IsCancellationRequested) ShowStaffDashboard();
    }
}
