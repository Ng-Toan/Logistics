using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Pricing;

public partial class PricingView : UserControl
{
    private sealed record DisplayTariff(RouteTariffResponse Tariff)
    {
        public string VehicleName => Tariff.VehicleName;
        public DateTimeOffset LocalEffective => Tariff.EffectiveFrom.ToOffset(TimeSpan.FromHours(7));
        public decimal ExtraStopVnd => Tariff.ExtraStopVnd;
    }
    private sealed record DisplayBand(string Range, decimal FareVnd);
    private Log37ApiClient Api => App.Services.GetRequiredService<Log37ApiClient>();
    private IReadOnlyList<RoutePricingVehicle> _vehicles = [];
    private IReadOnlyList<RouteTariffResponse> _tariffs = [];
    private bool _busy;

    public PricingView()
    {
        InitializeComponent();
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_busy) return;
        _busy = true;
        StatusText.Text = "Đang tải bảng giá…";
        try
        {
            var selectedVehicle = (VehicleFilter.SelectedItem as RoutePricingVehicle)?.Id;
            _vehicles = await Api.VehiclesAsync();
            _tariffs = await Api.TariffsAsync();
            VehicleFilter.ItemsSource = new[] { new RoutePricingVehicle(0, "Tất cả nhóm xe", 0) }.Concat(_vehicles);
            VehicleFilter.SelectedValuePath = nameof(RoutePricingVehicle.Id);
            VehicleFilter.SelectedValue = selectedVehicle ?? 0;
            ApplyFilter();
            StatusText.Text = _tariffs.Count == 0 ? "Chưa có bảng giá. Bấm Thêm bảng giá để cấu hình cước." : "";
        }
        catch (Exception e) when (e is HttpRequestException or AuthenticationApiException or JsonException or OperationCanceledException)
        { StatusText.Text = e.Message; }
        finally { _busy = false; }
    }

    private void ApplyFilter()
    {
        var vehicleId = (VehicleFilter.SelectedItem as RoutePricingVehicle)?.Id ?? 0;
        TariffGrid.ItemsSource = _tariffs.Where(t => vehicleId == 0 || t.VehicleTypeId == vehicleId).Select(t => new DisplayTariff(t)).ToArray();
        TariffGrid.SelectedIndex = 0;
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded) ApplyFilter(); }
    private void Tariff_Changed(object sender, SelectionChangedEventArgs e)
    {
        var bands = (TariffGrid.SelectedItem as DisplayTariff)?.Tariff.Bands;
        if (bands is not { Count: > 0 }) { BandGrid.ItemsSource = null; Above100Text.Text = ""; return; }
        BandGrid.ItemsSource = bands.Select((b, index) => new DisplayBand(index == 0 ? $"Đến {b.ThroughKm} km"
            : $"Trên {bands[index - 1].ThroughKm} đến {b.ThroughKm} km", b.FareVnd));
        Above100Text.Text = $"Trên 100 km · cộng {bands[^1].FareVnd / 100:N2}đ/km vượt mốc.";
    }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_vehicles.Count == 0) { StatusText.Text = "Danh mục chưa có nhóm xe đang hoạt động."; return; }
        var selected = (TariffGrid.SelectedItem as DisplayTariff)?.Tariff;
        var editor = new RouteTariffWindow(Api, _vehicles, _tariffs, selected) { Owner = Window.GetWindow(this) };
        if (editor.ShowDialog() == true) await LoadAsync();
    }
}
