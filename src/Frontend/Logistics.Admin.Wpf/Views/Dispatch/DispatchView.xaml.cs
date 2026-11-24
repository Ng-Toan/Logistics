using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Trips;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Dispatch;
public partial class DispatchView : UserControl
{
    private bool _busy;
    public DispatchView() { InitializeComponent(); Loaded += async (_, _) => await ReloadAsync(); }
    private void SetBusy(bool busy)
    {
        _busy = busy;
        ReloadButton.IsEnabled = TripGrid.IsEnabled = DriverBox.IsEnabled = !busy;
        AssignButton.IsEnabled = !busy && TripGrid.SelectedItem is not null && DriverBox.SelectedItem is not null;
    }
    private async Task ReloadAsync()
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            TripGrid.ItemsSource = (await App.Services.GetRequiredService<ITripApiClient>().ListAsync()).Where(t => t.Status == "WaitingAssignment").ToArray();
            DriverBox.ItemsSource = (await App.Services.GetRequiredService<IDriverApiClient>().GetDriversAsync()).Where(d => d.AccountStatus == "ACTIVE" && d.EmploymentStatus == "ACTIVE" && !d.MustChangePassword && d.VehicleTypeId is not null).Select(d => new ComboBoxItem { Content = $"{d.DriverCode} · {d.FullName} · {d.VehicleTypeName}", Tag = d }).ToArray();
            Feedback.Text = "Chọn chuyến và tài xế. Khi lưu, hệ thống kiểm lại ca, tải trọng, giấy phép và lịch trùng.";
        }
        catch (Exception error) { Feedback.Text = error.Message; }
        finally { SetBusy(false); }
    }
    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AssignButton is not null) AssignButton.IsEnabled = !_busy && TripGrid.SelectedItem is not null && DriverBox.SelectedItem is not null;
    }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await ReloadAsync();
    private async void Assign_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || TripGrid.SelectedItem is not TripSummaryResponse trip || DriverBox.SelectedItem is not ComboBoxItem { Tag: DriverListItemResponse driver }) return;
        if (MessageBox.Show($"Phân công chuyến {trip.TripCode} cho {driver.FullName}?", "Phân công trực tiếp", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        SetBusy(true);
        try { await App.Services.GetRequiredService<IDirectAssignmentApiClient>().AssignAsync(trip.Id, driver.Id); }
        catch (Exception error) { Feedback.Text = error.Message + " Tải lại để kiểm tra kết quả trước khi thử tiếp."; return; }
        finally { SetBusy(false); }
        await ReloadAsync();
    }
}
