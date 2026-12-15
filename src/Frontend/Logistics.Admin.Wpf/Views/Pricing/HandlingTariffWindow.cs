using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;

namespace Logistics.Admin.Wpf.Views.Pricing;

internal sealed partial class HandlingTariffWindow : Window
{
    public sealed class BandRow
    {
        public string ThroughKg { get; set; } = "";
        public string PriceVnd { get; set; } = "";
    }
    private readonly Log37ApiClient _api;
    private readonly ObservableCollection<BandRow> _rows;
    private bool _saving;
    private HandlingTariffInput? _pending;

    internal HandlingTariffWindow(Log37ApiClient api, IReadOnlyList<HandlingTariffResponse> tariffs)
    {
        _api = api; InitializeComponent();
        var now = DateTimeOffset.UtcNow;
        var current = tariffs.Where(t => t.EffectiveFrom <= now).OrderByDescending(t => t.EffectiveFrom).ThenByDescending(t => t.Id).FirstOrDefault();
        CurrentPriceText.Text = current is null ? "Chưa có bảng giá đang áp dụng." : $"Đang áp dụng từ {current.EffectiveFrom.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm} (UTC+7)";
        _date.SelectedDate = now.ToOffset(TimeSpan.FromHours(7)).Date;
        _rows = new((current?.Bands ?? []).Select(b => new BandRow
        {
            ThroughKg = b.ThroughKg.ToString("0.###", CultureInfo.InvariantCulture),
            PriceVnd = b.PriceVnd.ToString("0", CultureInfo.InvariantCulture)
        }));
        _grid.ItemsSource = _rows;
        Closing += (_, e) => e.Cancel = _saving;
    }
    private void AddBand_Click(object sender, RoutedEventArgs e)
    {
        var row = new BandRow(); _rows.Add(row); _grid.SelectedItem = row; _grid.ScrollIntoView(row);
    }
    private void RemoveBand_Click(object sender, RoutedEventArgs e)
    {
        if (_grid.SelectedItem is BandRow row) _rows.Remove(row);
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) { if (!_saving) Close(); }
    private async void Save(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        _grid.CommitEdit(DataGridEditingUnit.Cell, true); _grid.CommitEdit(DataGridEditingUnit.Row, true);
        var bands = new List<HandlingTariffBand>();
        foreach (var row in _rows)
        {
            if (!decimal.TryParse(row.ThroughKg.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var kg)
                || !decimal.TryParse(row.PriceVnd.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var fee))
            { _message.Text = "Nhập cận kg bằng số và giá nguyên VND, không dùng phân cách nghìn."; return; }
            bands.Add(new(kg, fee));
        }
        if (_date.SelectedDate is not { } date) { _message.Text = "Chọn ngày hiệu lực."; return; }
        var input = new HandlingTariffInput(new(DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified), TimeSpan.FromHours(7)), bands);
        if (_pending is not null && JsonSerializer.Serialize(_pending with { OperationId = Guid.Empty }) != JsonSerializer.Serialize(input))
        { _message.Text = "Lần lưu trước chưa rõ kết quả. Giữ nguyên nội dung và thử lại bằng cùng mã thao tác."; return; }
        _pending ??= input with { OperationId = Guid.NewGuid() };
        _saving = true; _save.IsEnabled = CancelButton.IsEnabled = _editor.IsEnabled = false;
        try { await _api.AddHandlingTariffAsync(_pending); _saving = false; DialogResult = true; }
        catch (Exception ex) when (ex is AuthenticationApiException or HttpRequestException or JsonException or OperationCanceledException)
        {
            if (ex is AuthenticationApiException { StatusCode: System.Net.HttpStatusCode.BadRequest }) _pending = null;
            _message.Text = ex.Message + (_pending is null ? "" : " Giữ nguyên và thử lại để kiểm tra kết quả.");
        }
        finally { _saving = false; _save.IsEnabled = CancelButton.IsEnabled = _editor.IsEnabled = true; }
    }
}
