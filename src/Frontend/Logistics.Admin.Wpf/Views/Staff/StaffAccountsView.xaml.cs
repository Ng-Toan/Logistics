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
    private StaffAccountResponse[] _accounts = [];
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
        var dialog = new StaffEditorWindow(_api) { Owner = Window.GetWindow(this) };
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
        EditButton.IsEnabled = !_busy && row is not null;
        ResetButton.IsEnabled = !_busy && row?.Status == "ACTIVE";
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
                new StaffCredentialsWindow(row.Username, result.TemporaryPassword) { Owner = Window.GetWindow(this) }.ShowDialog();
            }
            else await _api.LockAsync(row.AccountId, dialog.Reason!);
        });
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void Status_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();
    private void ApplyFilter()
    {
        if (Rows is null || Search is null || StatusFilter is null) return;
        var selected = (Rows.SelectedItem as StaffAccountResponse)?.AccountId;
        var search = Search.Text.Trim();
        var status = (StatusFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        var filtered = _accounts.Where(a => (string.IsNullOrEmpty(status) || a.Status == status)
            && $"{a.StaffCode} {a.FullName} {a.Username} {a.Phone} {a.Email}".Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        Rows.ItemsSource = filtered;
        Rows.SelectedItem = filtered.FirstOrDefault(a => a.AccountId == selected);
        if (ResultCount is { Visibility: Visibility.Visible })
            ResultCount.Text = $"{filtered.Length} / {_accounts.Length} tài khoản nhân viên";
        if (EmptyState is not null)
        {
            EmptyState.Text = _accounts.Length == 0 ? "Chưa có tài khoản nhân viên" : "Không tìm thấy nhân viên phù hợp";
            EmptyState.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Rows.SelectedItem is not StaffAccountResponse row) return;
        if (new StaffEditorWindow(_api, row) { Owner = Window.GetWindow(this) }.ShowDialog() == true) await RunAsync();
    }
    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Rows.SelectedItem is not StaffAccountResponse { Status: "ACTIVE" } row) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Cấp lại mật khẩu tạm cho {row.Username}?", "Cấp lại mật khẩu", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var command = Guid.NewGuid();
        await RunAsync(async () => {
            var result = await _api.ResetAsync(row.AccountId, new(row.RowVersion, command));
            new StaffCredentialsWindow(row.Username, result.TemporaryPassword) { Owner = Window.GetWindow(this) }.ShowDialog();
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
            _accounts = accounts;
            ResultCount.Visibility = Visibility.Visible;
            ApplyFilter();
            Feedback.Text = "";
        }
        catch (AuthenticationApiException error) { Feedback.Text = error.Message; }
        catch (Exception) { Feedback.Text = change is null
            ? "Không tải được danh sách. Dữ liệu trước đó được giữ lại; bấm Làm mới để thử lại."
            : "Chưa xác nhận được kết quả thao tác. Hãy tải lại danh sách trước khi thực hiện tiếp."; }
        finally
        {
            _busy = false;
            UpdateAvailableActions();
        }
    }
}
