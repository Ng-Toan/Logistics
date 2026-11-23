using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Drivers;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Drivers;

public partial class DriverView : UserControl
{
    private readonly IDriverApiClient _api;
    private readonly ObservableCollection<DriverListItemResponse> _drivers = [];
    private bool _loading;

    public DriverView() : this(App.Services.GetRequiredService<IDriverApiClient>()) { }

    internal DriverView(IDriverApiClient api)
    {
        InitializeComponent();
        _api = api;
        DataContext = this;
        DriverGrid.ItemsSource = _drivers;
        Loaded += async (_, _) => await LoadVehicleFilterAsync();
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async Task LoadVehicleFilterAsync()
    {
        try
        {
            var types = await _api.GetVehicleTypesAsync();
            var all = VehicleFilter.Items[0];
            VehicleFilter.Items.Clear();
            VehicleFilter.Items.Add(all);
            foreach (var type in types)
                VehicleFilter.Items.Add(new ComboBoxItem { Content = type.Name, Tag = type.Id });
            VehicleFilter.SelectedIndex = 0;
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task ReloadAsync()
    {
        if (_loading) return;
        _loading = true;
        UpdateActions();
        try
        {
            StatusText.Text = "Đang tải…";
            var result = await _api.GetDriversAsync();
            _drivers.Clear();
            foreach (var row in result) _drivers.Add(row);
            ApplyFilters();
        }
        catch (Exception ex) { ShowError(ex); StatusText.Text = "Không tải được dữ liệu"; }
        finally { _loading = false; UpdateActions(); }
    }

    private void ApplyFilters()
    {
        var search = SearchBox.Text.Trim();
        var accountStatus = SelectedCode(AccountFilter, "Mọi tài khoản");
        var readiness = SelectedCode(ReadinessFilter, "Mọi trạng thái");
        var employmentStatus = SelectedCode(EmploymentFilter, "Tất cả");
        var vehicleTypeId = VehicleFilter.SelectedItem is ComboBoxItem vehicleItem
            && long.TryParse(vehicleItem.Tag?.ToString(), out var parsedVehicleTypeId)
                ? parsedVehicleTypeId
                : (long?)null;
        var filtered = _drivers.Where(d =>
            (string.IsNullOrWhiteSpace(search) || d.DriverCode.Contains(search, StringComparison.OrdinalIgnoreCase)
             || d.FullName.Contains(search, StringComparison.OrdinalIgnoreCase)
             || d.Phone.Contains(search, StringComparison.OrdinalIgnoreCase)
             || (d.Email?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
             || d.Username.Contains(search, StringComparison.OrdinalIgnoreCase))
            && (accountStatus is null || d.AccountStatus == accountStatus)
            && (readiness is null || d.Readiness == readiness)
            && (employmentStatus is null || d.EmploymentStatus == employmentStatus)
            && (vehicleTypeId is null || d.VehicleTypeId == vehicleTypeId)).ToArray();
        DriverGrid.ItemsSource = filtered;
        StatusText.Text = _drivers.Count == 0 ? "Chưa có tài xế." : $"Hiển thị {filtered.Length}/{_drivers.Count} tài xế";
        UpdateActions();
    }

    private void DriverGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        if (DriverGrid is null || EditDriverButton is null || ReadinessButton is null
            || AccountButton is null || CreateDriverButton is null || ReloadDriverButton is null) return;
        var item = DriverGrid.SelectedItem as DriverListItemResponse;
        CreateDriverButton.IsEnabled = ReloadDriverButton.IsEnabled = DriverGrid.IsEnabled = !_loading;
        EditDriverButton.IsEnabled = AccountButton.IsEnabled = !_loading && item is not null;
        ReadinessButton.Content = item?.Readiness == "READY" ? "Tắt sẵn sàng" : "Bật sẵn sàng";
        ReadinessButton.IsEnabled = !_loading && item is { VehicleTypeId: not null, EmploymentStatus: "ACTIVE",
            AccountStatus: "ACTIVE", MustChangePassword: false };
        AccountButton.Content = item?.AccountStatus == "LOCKED" ? "Mở khóa tài khoản" : "Khóa tài khoản";
    }

    private static string? SelectedCode(ComboBox combo, string allLabel)
    {
        if (combo.SelectedItem is not ComboBoxItem item)
            return null;
        if (string.Equals(item.Content?.ToString(), allLabel, StringComparison.Ordinal))
            return null;
        return item.Tag?.ToString() ?? item.Content?.ToString();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => Filter_Changed(sender, e);

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        // XAML can raise SelectionChanged while InitializeComponent is still
        // constructing the remaining filters. Defer filtering until the view loads.
        if (!IsLoaded) return;
        ApplyFilters();
    }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var types = await _api.GetVehicleTypesAsync();
            var editor = new DriverEditorWindow(types, null) { Owner = Window.GetWindow(this) };
            if (editor.ShowDialog() != true) return;
            var created = await _api.CreateAsync(editor.CreateRequest!);
            var credentials = new DriverCredentialsWindow(
                created.Driver.DriverCode,
                created.Driver.Username,
                editor.TemporaryPassword,
                header: "Tạo tài khoản thành công",
                description: "Gửi thông tin đăng nhập cho Driver qua kênh ngoài. Mật khẩu tạm có hiệu lực 24 giờ.",
                title: "Driver được tạo")
            {
                Owner = Window.GetWindow(this)
            };
            credentials.ShowDialog();
            await ReloadAsync();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as DriverListItemResponse ?? DriverGrid.SelectedItem as DriverListItemResponse;
        if (_loading || item is null) return;
        try
        {
            var types = await _api.GetVehicleTypesAsync();
            var current = await _api.GetDriverAsync(item.Id);
            var editor = new DriverEditorWindow(types, current) { Owner = Window.GetWindow(this) };
            if (editor.ShowDialog() != true) return;
            await _api.UpdateAsync(item.Id, editor.UpdateRequest!);
            await ReloadAsync();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Readiness_Click(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as DriverListItemResponse ?? DriverGrid.SelectedItem as DriverListItemResponse;
        if (_loading || item is null) return;
        try
        {
            await _api.SetReadinessAsync(item.Id, item.Readiness != "READY");
            await ReloadAsync();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Account_Click(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as DriverListItemResponse ?? DriverGrid.SelectedItem as DriverListItemResponse;
        if (_loading || item is null) return;
        if (item.AccountStatus == "ACTIVE")
        {
            var reason = AskReason($"Lý do khóa tài khoản {item.Username}");
            if (reason is null) return;
            try { await _api.LockAsync(item.Id, new LockDriverAccountRequest { Reason = reason }); await ReloadAsync(); }
            catch (Exception ex) { ShowError(ex); }
            return;
        }

        var unlockReason = AskReason($"Lý do mở khóa tài khoản {item.Username} và cấp mật khẩu tạm mới");
        if (unlockReason is null) return;
        try
        {
            var result = await _api.UnlockAsync(item.Id, new UnlockDriverAccountRequest { Reason = unlockReason });
            if (result.NewTemporaryPassword is not null)
            {
                var credentials = new DriverCredentialsWindow(
                    result.Driver.DriverCode,
                    result.Driver.Username,
                    result.NewTemporaryPassword,
                    header: "Đã mở khóa tài khoản",
                    description: "Gửi mật khẩu tạm mới cho Driver qua kênh ngoài. Mật khẩu có hiệu lực 24 giờ.",
                    title: "Mật khẩu tạm mới")
                {
                    Owner = Window.GetWindow(this)
                };
                credentials.ShowDialog();
            }
            await ReloadAsync();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private string? AskReason(string title)
    {
        var dialog = new DriverActionReasonDialog(title) { Owner = Window.GetWindow(this) };
        return dialog.ShowDialog() == true ? dialog.Reason : null;
    }

    private static void ShowError(Exception ex) => MessageBox.Show(ex.Message, "Không thể hoàn tất thao tác", MessageBoxButton.OK, MessageBoxImage.Warning);
}
