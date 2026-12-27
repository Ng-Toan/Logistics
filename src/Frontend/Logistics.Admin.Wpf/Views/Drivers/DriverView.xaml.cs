using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Globalization;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Drivers;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Drivers;

public partial class DriverView : UserControl
{
    private readonly IDriverApiClient _api;
    private readonly ObservableCollection<DriverListItemResponse> _drivers = [];
    private bool _loading;
    private bool _outcomeUnknown;
    private string _appliedSearch="";

    public DriverView() : this(App.Services.GetRequiredService<IDriverApiClient>()) { }

    internal DriverView(IDriverApiClient api)
    {
        InitializeComponent();
        _api = api;
        DataContext = this;
        AccountFilter.ItemsSource=new RequestStatusOption[]{new("","Mọi tài khoản"),new("ACTIVE","Đang hoạt động"),new("LOCKED","Đã khóa")};
        EmploymentFilter.ItemsSource=new RequestStatusOption[]{new("","Tất cả"),new("ACTIVE","Đang làm"),new("ON_LEAVE","Tạm nghỉ"),new("TERMINATED","Đã nghỉ việc")};
        VehicleFilter.ItemsSource=new RequestStatusOption[]{new("","Tất cả loại xe")};
        AccountFilter.SelectedIndex=EmploymentFilter.SelectedIndex=VehicleFilter.SelectedIndex=0;
        DriverGrid.ItemsSource = _drivers;
        Loaded += async (_, _) => await LoadVehicleFilterAsync();
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async Task LoadVehicleFilterAsync()
    {
        try
        {
            var types = await _api.GetVehicleTypesAsync();
            var selected=(VehicleFilter.SelectedItem as RequestStatusOption)?.Code??"";
            var choices=new[]{new RequestStatusOption("","Tất cả loại xe")}.Concat(types.Select(t=>new RequestStatusOption(t.Id.ToString(CultureInfo.InvariantCulture),t.Name))).ToArray();
            VehicleFilter.ItemsSource=choices;
            VehicleFilter.SelectedValue=choices.Any(c=>c.Code==selected)?selected:"";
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
            foreach (var row in result.OrderByDescending(d=>d.Id)) _drivers.Add(row);
            _outcomeUnknown = false;
            ApplyFilters(true);
        }
        catch (Exception ex) { ShowError(ex); StatusText.Text = "Không tải được dữ liệu"; }
        finally { _loading = false; UpdateActions(); }
    }

    private void ApplyFilters(bool applySearch=false)
    {
        if(applySearch)_appliedSearch=SearchBox.Text.Trim();
        var search = _appliedSearch;
        var phoneSearch=DriverProfileValidation.NormalizePhone(search);
        var accountStatus = SelectedCode(AccountFilter);
        var employmentStatus = SelectedCode(EmploymentFilter);
        var vehicleTypeId = VehicleFilter.SelectedItem is RequestStatusOption vehicleItem
            && long.TryParse(vehicleItem.Code, out var parsedVehicleTypeId)
                ? parsedVehicleTypeId
                : (long?)null;
        var filtered = _drivers.Where(d =>
            (string.IsNullOrWhiteSpace(search) || d.DriverCode.Contains(search, StringComparison.OrdinalIgnoreCase)
             || d.FullName.Contains(search, StringComparison.OrdinalIgnoreCase)
             || d.Phone.Contains(search, StringComparison.OrdinalIgnoreCase)
             || phoneSearch.Length>0&&phoneSearch.All(c=>c is >= '0' and <= '9')&&DriverProfileValidation.NormalizePhone(d.Phone).Contains(phoneSearch,StringComparison.Ordinal)
             || (d.Email?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
             || d.Username.Contains(search, StringComparison.OrdinalIgnoreCase))
            && (accountStatus is null || d.AccountStatus == accountStatus)
            && (employmentStatus is null || d.EmploymentStatus == employmentStatus)
            && (vehicleTypeId is null || d.VehicleTypeId == vehicleTypeId)).OrderByDescending(d=>d.Id).ToArray();
        DriverGrid.ItemsSource = filtered;
        StatusText.Text = _drivers.Count == 0 ? "Chưa có tài xế." : $"Hiển thị {filtered.Length}/{_drivers.Count} tài xế";
        UpdateActions();
    }

    private void DriverGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        if (DriverGrid is null || EditDriverButton is null
            || AccountButton is null || CreateDriverButton is null || ReloadDriverButton is null) return;
        var item = DriverGrid.SelectedItem as DriverListItemResponse;
        ReloadDriverButton.IsEnabled = DriverGrid.IsEnabled = !_loading;
        CreateDriverButton.IsEnabled = !_loading && !_outcomeUnknown;
        SearchDriverButton.IsEnabled = !_loading && !string.IsNullOrWhiteSpace(SearchBox.Text);
        EditDriverButton.IsEnabled = AccountButton.IsEnabled = !_loading && !_outcomeUnknown && item is not null;
        AccountButton.Content = item?.AccountStatus == "LOCKED" ? "Mở khóa tài khoản" : "Khóa tài khoản";
    }

    private static string? SelectedCode(ComboBox combo)=>combo.SelectedItem is RequestStatusOption {Code:{Length:>0} code}?code:null;

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if(!IsLoaded)return;
        if(string.IsNullOrWhiteSpace(SearchBox.Text))ApplyFilters(true);
        UpdateActions();
    }
    private void Search_Click(object sender,RoutedEventArgs e){if(!_loading&&!string.IsNullOrWhiteSpace(SearchBox.Text))ApplyFilters(true);}
    private void Search_KeyDown(object sender,KeyEventArgs e){if(e.Key==Key.Enter){e.Handled=true;Search_Click(sender,e);}}

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        // XAML can raise SelectionChanged while InitializeComponent is still
        // constructing the remaining filters. Defer filtering until the view loads.
        if (!IsLoaded) return;
        ApplyFilters(true);
    }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _outcomeUnknown) return;
        _loading = true;
        UpdateActions();
        DriverCreatedResponse? created = null;
        try
        {
            var types = await _api.GetVehicleTypesAsync();
            var editor = new DriverEditorWindow(types, null, submitAsync: async win =>
            {
                created = await _api.CreateAsync(win.CreateRequest!);
                return true;
            }) { Owner = Window.GetWindow(this) };
            var saved = editor.ShowDialog() == true;
            if (!saved)
            {
                if (editor.OutcomeUnknown)
                {
                    MarkOutcomeUnknown("Chưa rõ kết quả tạo tài xế. Hãy bấm Làm mới để đối chiếu danh sách.");
                }
                return;
            }
            if (created is not null)
            {
                var credentials = new DriverCredentialsWindow(
                    created.Driver.DriverCode,
                    created.Driver.Username,
                    editor.TemporaryPassword,
                    header: "Tạo tài khoản thành công",
                    description: "Gửi thông tin đăng nhập cho Driver qua kênh ngoài. Mật khẩu tạm có hiệu lực theo cấu hình hệ thống tại lúc cấp.",
                    title: "Driver được tạo")
                {
                    Owner = Window.GetWindow(this)
                };
                credentials.ShowDialog();
            }
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _loading = false; UpdateActions(); }
        if (created is not null)
        {
            await ReloadAsync();
        }
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as DriverListItemResponse ?? DriverGrid.SelectedItem as DriverListItemResponse;
        if (_loading || _outcomeUnknown || item is null) return;
        _loading = true;
        UpdateActions();
        var updated = false;
        try
        {
            var types = await _api.GetVehicleTypesAsync();
            var current = await _api.GetDriverAsync(item.Id);
            var editor = new DriverEditorWindow(types, current, submitAsync: async win =>
            {
                await _api.UpdateAsync(item.Id, win.UpdateRequest!);
                return true;
            }) { Owner = Window.GetWindow(this) };
            updated = editor.ShowDialog() == true;
            if (!updated && editor.OutcomeUnknown)
            {
                MarkOutcomeUnknown("Chưa rõ kết quả cập nhật tài xế. Hãy bấm Làm mới để đối chiếu danh sách.");
            }
        }
        catch (Exception ex) { ShowError(ex); }
        finally { _loading = false; UpdateActions(); }
        if (updated)
        {
            await ReloadAsync();
        }
    }

    private async void Account_Click(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as DriverListItemResponse ?? DriverGrid.SelectedItem as DriverListItemResponse;
        if (_loading || _outcomeUnknown || item is null) return;
        if (item.AccountStatus == "ACTIVE")
        {
            var dialog = new DriverActionReasonDialog(
                $"Lý do khóa tài khoản {item.Username}",
                onSubmit: async reason =>
                {
                    try
                    {
                        await _api.LockAsync(item.Id, new LockDriverAccountRequest { Reason = reason });
                        return ModalSubmitResult.Success();
                    }
                    catch (AuthenticationApiException ex) when (ex.OutcomeUnknown)
                    {
                        return ModalSubmitResult.UncertainResult(
                            UserFacingError.Format(ex, "Chưa xác định được kết quả khóa tài khoản. Hãy bấm Làm mới để đối chiếu."));
                    }
                    catch (AuthenticationApiException ex)
                    {
                        return ModalSubmitResult.Rejected(
                            UserFacingError.Format(ex, "Không thể khóa tài khoản."));
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        return ModalSubmitResult.UncertainResult(
                            UserFacingError.Format(ex, "Chưa xác định được kết quả khóa tài khoản. Hãy bấm Làm mới để đối chiếu."));
                    }
                })
            {
                Owner = Window.GetWindow(this)
            };

            if (dialog.ShowDialog() == true)
            {
                await ReloadAsync();
            }
            else if (dialog.OutcomeUnknown)
            {
                MarkOutcomeUnknown("Chưa xác định được kết quả khóa tài khoản. Hãy bấm Làm mới để đối chiếu.");
            }
            return;
        }

        DriverAccountActionResponse? unlockResult = null;
        var unlockDialog = new DriverActionReasonDialog(
            $"Lý do mở khóa tài khoản {item.Username} và cấp mật khẩu tạm mới",
            onSubmit: async reason =>
            {
                try
                {
                    unlockResult = await _api.UnlockAsync(item.Id, new UnlockDriverAccountRequest { Reason = reason });
                    return ModalSubmitResult.Success();
                }
                catch (AuthenticationApiException ex) when (ex.OutcomeUnknown)
                {
                    return ModalSubmitResult.UncertainResult(
                        UserFacingError.Format(ex, "Chưa xác định được kết quả mở khóa tài khoản. Hãy bấm Làm mới để đối chiếu."));
                }
                catch (AuthenticationApiException ex)
                {
                    return ModalSubmitResult.Rejected(
                        UserFacingError.Format(ex, "Không thể mở khóa tài khoản."));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return ModalSubmitResult.UncertainResult(
                        UserFacingError.Format(ex, "Chưa xác định được kết quả mở khóa tài khoản. Hãy bấm Làm mới để đối chiếu."));
                }
            })
        {
            Owner = Window.GetWindow(this)
        };

        if (unlockDialog.ShowDialog() == true)
        {
            if (unlockResult?.NewTemporaryPassword is not null)
            {
                var credentials = new DriverCredentialsWindow(
                    unlockResult.Driver.DriverCode,
                    unlockResult.Driver.Username,
                    unlockResult.NewTemporaryPassword,
                    header: "Đã mở khóa tài khoản",
                    description: "Gửi mật khẩu tạm mới cho Driver qua kênh ngoài. Mật khẩu có hiệu lực theo cấu hình hệ thống tại lúc cấp.",
                    title: "Mật khẩu tạm mới")
                {
                    Owner = Window.GetWindow(this)
                };
                credentials.ShowDialog();
            }

            await ReloadAsync();
        }
        else if (unlockDialog.OutcomeUnknown)
        {
            MarkOutcomeUnknown("Chưa xác định được kết quả mở khóa tài khoản. Hãy bấm Làm mới để đối chiếu.");
        }
    }

    private void MarkOutcomeUnknown(string message)
    {
        _outcomeUnknown = true;
        StatusText.Text = message;
        UpdateActions();
    }

    private static void ShowError(Exception ex) => MessageBox.Show(
        UserFacingError.Format(ex, "Không thể hoàn tất thao tác."),
        "Không thể hoàn tất thao tác",
        MessageBoxButton.OK,
        MessageBoxImage.Warning);
}
