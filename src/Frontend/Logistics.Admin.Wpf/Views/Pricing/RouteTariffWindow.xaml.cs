using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;

namespace Logistics.Admin.Wpf.Views.Pricing;

public partial class RouteTariffWindow : Window
{
    private sealed class BandEditor(int throughKm, int previousKm, string fare)
    {
        public int ThroughKm { get; } = throughKm;
        public string Range { get; } = previousKm == 0 ? $"Đến {throughKm} km" : $"Trên {previousKm} đến {throughKm} km";
        public string Fare { get; set; } = fare;
    }

    private readonly Log37ApiClient _api;
    private readonly IReadOnlyList<RouteTariffResponse> _tariffs;
    private static readonly TimeSpan Vietnam = TimeSpan.FromHours(7);
    private static readonly int[] DefaultBands = [5, 10, 20, 30, 40, 50, 60, 80, 100];
    private BandEditor[] _bands = [];
    private bool _saving;
    private RouteTariffInput? _pendingSave;

    internal RouteTariffWindow(Log37ApiClient api, IReadOnlyList<RoutePricingVehicle> vehicles,
        IReadOnlyList<RouteTariffResponse> tariffs, RouteTariffResponse? selected)
    {
        _api = api;
        _tariffs = tariffs;
        InitializeComponent();
        Vehicles.ItemsSource = vehicles;
        Vehicles.SelectedItem = vehicles.FirstOrDefault(v => v.Id == selected?.VehicleTypeId) ?? vehicles.First();
        if (selected is not null && (Vehicles.SelectedItem as RoutePricingVehicle)?.Id == selected.VehicleTypeId)
            ShowBands(selected);
        EffectiveDate.SelectedDate = DateTimeOffset.UtcNow.ToOffset(Vietnam).Date;
        Closing += (_, e) => e.Cancel = _saving;
    }

    private void Vehicle_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Vehicles.SelectedItem is RoutePricingVehicle vehicle)
            ShowBands(_tariffs.FirstOrDefault(t => t.VehicleTypeId == vehicle.Id && t.EffectiveFrom <= DateTimeOffset.UtcNow));
    }

    private void ShowBands(RouteTariffResponse? tariff)
    {
        var bands = tariff?.Bands ?? DefaultBands.Select(km => new RouteTariffBand(km, 0)).ToArray();
        _bands = bands.Select((b, i) => new BandEditor(b.ThroughKm, i == 0 ? 0 : bands[i - 1].ThroughKm,
            tariff is null ? "" : b.FareVnd.ToString("0", CultureInfo.InvariantCulture))).ToArray();
        BandsGrid.ItemsSource = _bands;
        StopFee.Text = tariff?.ExtraStopVnd.ToString("0", CultureInfo.InvariantCulture) ?? "";
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        if (Vehicles.SelectedItem is not RoutePricingVehicle vehicle || EffectiveDate.SelectedDate is not { } date
            || !Money(StopFee.Text, out var stopFee))
        {
            Message.Text = "Chọn nhóm xe, ngày hiệu lực và nhập phí dừng thêm bằng số nguyên.";
            return;
        }
        List<RouteTariffBand> bands = [];
        foreach (var row in _bands)
        {
            if (!Money(row.Fare, out var fare) || fare <= 0)
            {
                Message.Text = $"Nhập giá trọn chuyến bằng số nguyên dương cho dải {row.Range.ToLowerInvariant()}.";
                return;
            }
            bands.Add(new(row.ThroughKm, fare));
        }
        var input = new RouteTariffInput(vehicle.Id, new(DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified), Vietnam), bands, stopFee);
        if (_pendingSave is not null && JsonSerializer.Serialize(_pendingSave with { OperationId = Guid.Empty }) != JsonSerializer.Serialize(input))
        {
            Message.Text = "Lần lưu trước chưa rõ kết quả. Giữ nguyên nội dung và thử lại để xác nhận trước khi tạo phiên bản khác.";
            return;
        }
        _pendingSave ??= input with { OperationId = Guid.NewGuid() };
        _saving = true;
        SaveButton.IsEnabled = false;
        try
        {
            await _api.AddTariffAsync(_pendingSave);
        }
        catch (Exception ex) when (ex is HttpRequestException or AuthenticationApiException or JsonException or OperationCanceledException)
        {
            if (ex is AuthenticationApiException { StatusCode: System.Net.HttpStatusCode.BadRequest })
                _pendingSave = null;
            Message.Text = _pendingSave is null ? ex.Message
                : "Chưa rõ kết quả lưu. Giữ nguyên nội dung và bấm Lưu lại để kiểm tra bằng cùng mã thao tác. " + ex.Message;
            return;
        }
        finally { _saving = false; SaveButton.IsEnabled = true; }
        DialogResult = true;
    }

    private static bool Money(string? input, out decimal amount) =>
        decimal.TryParse(input?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out amount);
}