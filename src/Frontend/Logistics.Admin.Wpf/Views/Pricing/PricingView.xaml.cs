using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Pricing;

public partial class PricingView : UserControl
{
    private static readonly TimeSpan Vietnam = TimeSpan.FromHours(7);
    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");
    private sealed record DisplayTariff(RouteTariffResponse Tariff)
    {
        public string VehicleName => Tariff.VehicleName;
        public DateTimeOffset LocalEffective => Tariff.EffectiveFrom.ToOffset(Vietnam);
        public decimal ExtraStopVnd => Tariff.ExtraStopVnd;
    }
    private sealed record DisplayBand(string Range, decimal FareVnd);
    private sealed record DisplayFuture(string Title, string Details);
    private readonly Log37ApiClient? _api;
    private readonly TimeProvider _clock;
    private Log37ApiClient Api => _api ?? App.Services.GetRequiredService<Log37ApiClient>();
    private IReadOnlyList<RoutePricingVehicle> _vehicles = [];
    private IReadOnlyList<RouteTariffResponse> _tariffs = [];
    private IReadOnlyList<HandlingTariffResponse> _handling = [];
    private bool _busy, _routeLoaded, _handlingLoaded, _initialized;
    private bool IsHandling => HandlingTab.IsChecked == true;

    public PricingView() : this(null) { }
    internal PricingView(Log37ApiClient? api, TimeProvider? clock = null, bool readOnly = false)
    {
        _api = api; _clock = clock ?? TimeProvider.System;
        InitializeComponent();
        if (readOnly || (api is null && Application.Current is App && WorkspaceAccess.IsStaff(App.Services.GetRequiredService<IAuthenticationSession>())))
            UpdatePriceButton.Visibility = Visibility.Collapsed;
        RouteTab.GroupName = HandlingTab.GroupName = "Pricing-" + Guid.NewGuid().ToString("N");
        _initialized = true;
        Loaded += async (_, _) => await LoadAsync();
    }
    internal Task RefreshAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        if (_busy) return;
        var handling = IsHandling;
        SetBusy(true); StatusText.Text = "Đang tải bảng giá…";
        try
        {
            if (handling)
            {
                var rows = await Api.HandlingTariffsAsync();
                _handling = rows; _handlingLoaded = true; ShowHandling();
            }
            else
            {
                var selectedVehicle = (VehicleFilter.SelectedItem as RoutePricingVehicle)?.Id;
                var vehicles = await Api.VehiclesAsync();
                var tariffs = await Api.TariffsAsync();
                _vehicles = vehicles; _tariffs = tariffs; _routeLoaded = true;
                VehicleFilter.ItemsSource = new[] { new RoutePricingVehicle(0, "Tất cả nhóm xe", 0) }.Concat(_vehicles);
                VehicleFilter.SelectedValuePath = nameof(RoutePricingVehicle.Id);
                VehicleFilter.SelectedValue = selectedVehicle ?? 0;
                ApplyFilter();
            }
            ShowFuture(); StatusText.Text = "";
        }
        catch (Exception e) when (e is HttpRequestException or AuthenticationApiException or JsonException or OperationCanceledException)
        { StatusText.Text = e.Message; }
        finally
        {
            SetBusy(false);
            if (handling != IsHandling && !(IsHandling ? _handlingLoaded : _routeLoaded)) await LoadAsync();
        }
    }
    private void SetBusy(bool busy)
    {
        _busy = busy; UpdatePriceButton.IsEnabled = ReloadButton.IsEnabled = !busy;
    }
    private void ApplyFilter()
    {
        var vehicle = (VehicleFilter.SelectedItem as RoutePricingVehicle)?.Id ?? 0;
        var selected = (TariffGrid.SelectedItem as DisplayTariff)?.Tariff.VehicleTypeId;
        TariffGrid.ItemsSource = _tariffs.Where(t => t.EffectiveFrom <= _clock.GetUtcNow() && (vehicle == 0 || t.VehicleTypeId == vehicle))
            .GroupBy(t => t.VehicleTypeId).Select(g => new DisplayTariff(g.OrderByDescending(t => t.EffectiveFrom).ThenByDescending(t => t.Id).First())).ToArray();
        TariffGrid.SelectedItem = TariffGrid.Items.OfType<DisplayTariff>().FirstOrDefault(t => t.Tariff.VehicleTypeId == selected);
        if (TariffGrid.SelectedItem is null) TariffGrid.SelectedIndex = 0;
        if (!IsHandling) ShowFuture();
    }
    private void ShowHandling()
    {
        var current = _handling.Where(t => t.EffectiveFrom <= _clock.GetUtcNow()).OrderByDescending(t => t.EffectiveFrom).ThenByDescending(t => t.Id).FirstOrDefault();
        HandlingStatusBanner.Background = new SolidColorBrush(current is null ? Color.FromRgb(241,245,249) : Color.FromRgb(240,253,244));
        HandlingStatusBanner.BorderBrush = new SolidColorBrush(current is null ? Color.FromRgb(220,229,241) : Color.FromRgb(187,230,196));
        HandlingStateText.Foreground = new SolidColorBrush(current is null ? Color.FromRgb(100,116,139) : Color.FromRgb(22,128,60));
        HandlingStateText.Text = current is null ? "Chưa có bảng đang áp dụng" : "●  Đang áp dụng";
        HandlingEffectiveText.Text = current is null ? "" : $"Hiệu lực từ {current.EffectiveFrom.ToOffset(Vietnam):dd/MM/yyyy HH:mm} (UTC+7)";
        HandlingEmptyText.Visibility = current is null ? Visibility.Visible : Visibility.Collapsed;
        HandlingBandGrid.ItemsSource = current?.Bands.Select((b, i) => new DisplayBand($"Trên {Kg(i == 0 ? 0 : current.Bands[i - 1].ThroughKg)} đến {Kg(b.ThroughKg)} kg", b.PriceVnd)).ToArray();
    }
    private static string Kg(decimal value) => value.ToString("#,##0.###", Vietnamese);
    private void ShowFuture()
    {
        if (!_initialized) return;
        var now = _clock.GetUtcNow();
        var vehicle = (VehicleFilter.SelectedItem as RoutePricingVehicle)?.Id ?? 0;
        var rows = IsHandling
            ? _handling.Where(t => t.EffectiveFrom > now).OrderBy(t => t.EffectiveFrom).Select(t => new DisplayFuture($"Bốc/dỡ · Từ {t.EffectiveFrom.ToOffset(Vietnam):dd/MM/yyyy HH:mm}",
                string.Join("; ", t.Bands.Select((b, i) => $"Trên {Kg(i == 0 ? 0 : t.Bands[i - 1].ThroughKg)} đến {Kg(b.ThroughKg)} kg: {b.PriceVnd.ToString("N0", Vietnamese)}đ/điểm")))).ToArray()
            : _tariffs.Where(t => t.EffectiveFrom > now && (vehicle == 0 || t.VehicleTypeId == vehicle)).OrderBy(t => t.EffectiveFrom).Select(t => new DisplayFuture($"{t.VehicleName} · Từ {t.EffectiveFrom.ToOffset(Vietnam):dd/MM/yyyy HH:mm}",
                $"{t.Bands.Count} dải cước · Phí điểm thêm {t.ExtraStopVnd.ToString("N0", Vietnamese)}đ")).ToArray();
        FuturePanel.Header = $"Sắp áp dụng ({rows.Length})";
        FutureItems.ItemsSource = rows; FuturePanel.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        RouteContent.Visibility = IsHandling ? Visibility.Collapsed : Visibility.Visible;
        HandlingContent.Visibility = IsHandling ? Visibility.Visible : Visibility.Collapsed;
        FuturePanel.IsExpanded = false; StatusText.Text = "";
        if (IsHandling) ShowHandling(); else ApplyFilter();
        ShowFuture();
        if (!(IsHandling ? _handlingLoaded : _routeLoaded)) await LoadAsync();
    }
    private void HandlingCards_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        var stacked = e.NewSize.Width < 820;
        Grid.SetRow(HandlingInfoCard, stacked ? 1 : 0); Grid.SetColumn(HandlingInfoCard, stacked ? 0 : 2);
        Grid.SetColumnSpan(HandlingInfoCard, stacked ? 3 : 1); Grid.SetColumnSpan(HandlingPriceCard, stacked ? 3 : 1);
        HandlingInfoCard.Margin = stacked ? new(0, 16, 0, 0) : new Thickness(0);
    }
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (_initialized) ApplyFilter(); }
    private void Tariff_Changed(object sender, SelectionChangedEventArgs e)
    {
        var bands = (TariffGrid.SelectedItem as DisplayTariff)?.Tariff.Bands;
        if (bands is not { Count: > 0 }) { BandGrid.ItemsSource = null; Above100Text.Text = ""; return; }
        BandGrid.ItemsSource = bands.Select((b, i) => new DisplayBand(i == 0 ? $"Đến {b.ThroughKm} km" : $"Trên {bands[i - 1].ThroughKm} đến {b.ThroughKm} km", b.FareVnd));
        Above100Text.Text = $"Trên 100 km · cộng {bands[^1].FareVnd / 100:N2}đ/km vượt mốc.";
    }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (IsHandling)
        {
            var editor = new HandlingTariffWindow(Api, _handling) { Owner = Window.GetWindow(this) };
            if (editor.ShowDialog() == true) await LoadAsync();
            return;
        }
        if (_vehicles.Count == 0) { StatusText.Text = "Danh mục chưa có nhóm xe đang hoạt động."; return; }
        var selected = (TariffGrid.SelectedItem as DisplayTariff)?.Tariff;
        var routeEditor = new RouteTariffWindow(Api, _vehicles, _tariffs, selected) { Owner = Window.GetWindow(this) };
        if (routeEditor.ShowDialog() == true) await LoadAsync();
    }
}
