using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Views.Staff;

public partial class StaffAccountsView : UserControl
{
    private readonly StaffAccountsApiClient _api;
    private bool _busy;
    public StaffAccountsView(StaffAccountsApiClient api)
    {
        InitializeComponent();
        _api = api;
        UpdateAvailableActions();
        Loaded += async (_, _) => await RunAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var username = new TextBox { MaxLength = 100 };
        var password = new PasswordBox { MaxLength = 128 };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var create = new Button { Content = "Tạo tài khoản", IsDefault = true, Margin = new Thickness(0, 12, 0, 0) };
        var form = new StackPanel { Margin = new Thickness(20) };
        form.Children.Add(new TextBlock { Text = "Tên đăng nhập" });
        form.Children.Add(username);
        form.Children.Add(new TextBlock { Text = "Mật khẩu tạm (ít nhất 12 ký tự)", Margin = new Thickness(0, 8, 0, 0) });
        form.Children.Add(password);
        form.Children.Add(error);
        form.Children.Add(create);
        var dialog = new Window { Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = "Tạo tài khoản nhân viên", Width = 420, SizeToContent = SizeToContent.Height, Content = form };
        dialog.Closing += (_, args) => args.Cancel = !form.IsEnabled;
        create.Click += async (_, _) =>
        {
            if (username.Text.Trim().Length < 3 || password.Password.Length < 12)
            {
                error.Text = "Tên đăng nhập cần ít nhất 3 ký tự và mật khẩu tạm cần ít nhất 12 ký tự.";
                return;
            }
            form.IsEnabled = false;
            try
            {
                await _api.CreateAsync(new(username.Text.Trim(), password.Password));
                password.Clear();
                form.IsEnabled = true;
                dialog.DialogResult = true;
            }
            catch (Exception failure) { error.Text = failure.Message; }
            finally { form.IsEnabled = true; }
        };
        if (dialog.ShowDialog() == true) await RunAsync();
    }

    private void Rows_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAvailableActions();

    private void UpdateAvailableActions()
    {
        var row = Rows.SelectedItem as StaffAccountResponse;
        var locked = row?.Status == "LOCKED";
        AccountAction.Content = locked ? "Mở khóa" : "Khóa";
        AccountAction.Tag = locked ? "LockOpen24" : "LockClosed24";
        AccountAction.IsEnabled = !_busy && row?.Status is "ACTIVE" or "LOCKED";
        CreateButton.IsEnabled = ReloadButton.IsEnabled = !_busy;
    }

    private async void AccountAction_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Rows.SelectedItem is not StaffAccountResponse row || row.Status is not ("ACTIVE" or "LOCKED"))
            return;
        var unlock = row.Status == "LOCKED";
        var title = unlock ? "Mở khóa nhân viên" : "Khóa nhân viên";
        var dialog = new DriverActionReasonDialog($"{title} — {row.Username}", maxLength: 4000) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        await RunAsync(async () =>
        {
            if (unlock)
            {
                var result = await _api.UnlockAsync(row.AccountId, dialog.Reason!);
                MessageBox.Show(Window.GetWindow(this), $"Mật khẩu tạm mới: {result.TemporaryPassword}", title);
            }
            else await _api.LockAsync(row.AccountId, dialog.Reason!);
        });
    }

    private async Task RunAsync(Func<Task>? change = null)
    {
        if (_busy) return;
        _busy = true;
        UpdateAvailableActions();
        Feedback.Text = change is null ? "Đang tải danh sách nhân viên…" : "Đang cập nhật tài khoản…";
        EmptyState.Visibility = Visibility.Collapsed;
        try
        {
            if (change is not null) await change();
            var selectedId = (Rows.SelectedItem as StaffAccountResponse)?.AccountId;
            var accounts = await _api.ListAsync();
            Rows.ItemsSource = accounts;
            Rows.SelectedItem = accounts.FirstOrDefault(account => account.AccountId == selectedId);
            Feedback.Text = accounts.Length == 0 ? "" : $"Đã tải {accounts.Length} tài khoản nhân viên.";
            EmptyState.Text = "Chưa có tài khoản nhân viên";
            EmptyState.Visibility = accounts.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception error) { Feedback.Text = error.Message; }
        finally
        {
            _busy = false;
            UpdateAvailableActions();
        }
    }
}
