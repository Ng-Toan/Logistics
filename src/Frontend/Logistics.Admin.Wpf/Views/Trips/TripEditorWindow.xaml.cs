using System.Globalization;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public partial class TripEditorWindow : Window
{
    private readonly ITripApiClient _api;
    private readonly long? _editingId;
    private TripSummaryResponse? _editing;
    private TripCreatePreviewResponse? _preview;
    private bool _loading;
    private bool _saving;
    private bool _detailReady;
    private int _previewVersion;

    internal TripEditorWindow(ITripApiClient api, TripSummaryResponse? editing)
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            SetDateWatermark(StartDate);
            SetDateWatermark(EndDate);
        };
        var hours = Enumerable.Range(0, 24).Select(value => value.ToString("00")).ToArray();
        var minutes = Enumerable.Range(0, 60).Select(value => value.ToString("00")).ToArray();
        StartHour.ItemsSource = hours;
        EndHour.ItemsSource = hours;
        StartMinute.ItemsSource = minutes;
        EndMinute.ItemsSource = minutes;
        _api = api;
        _editingId = editing?.Id;
        SaveButton.IsEnabled = false;
        if (editing is null)
            Loaded += async (_, _) => await LoadEligibleAsync();
        else
        {
            Title = "Điều chỉnh giờ chuyến";
            FormEyebrow.Text = "ĐIỀU PHỐI  /  ĐIỀU CHỈNH THỜI GIAN";
            Heading.Text = "Điều chỉnh giờ dự kiến";
            FooterHint.Text = "Chỉ điều chỉnh thời gian của chuyến đang chờ phân công";
            SaveButton.Content = "Lưu thay đổi";
            RequestSection.Visibility = Visibility.Collapsed;
            ContactSection.Visibility = Visibility.Collapsed;
            ReloadDetailButton.Visibility = Visibility.Visible;
            Loaded += async (_, _) => await LoadEditingDetailAsync();
        }
    }

    private async Task LoadEligibleAsync()
    {
        try
        {
            _loading = true;
            var requests = await _api.EligibleRequestsAsync();
            RequestPicker.ItemsSource = requests.Select(r => new RequestOption(r)).ToArray();
            if (requests.Count == 0)
                PreviewText.Text = "Hiện chưa có yêu cầu đủ điều kiện để tạo chuyến.";
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { _loading = false; }
    }

    private async void RequestPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var version = ++_previewVersion;
        _preview = null;
        CustomerContactConfirmed.IsChecked = false;
        ContactNote.Clear();
        StartDate.SelectedDate = EndDate.SelectedDate = null;
        StartHour.Text = StartMinute.Text = EndHour.Text = EndMinute.Text = "";
        ErrorText.Visibility = Visibility.Collapsed;
        SaveButton.IsEnabled = false;
        if (RequestPicker.SelectedItem is not RequestOption option)
        {
            PreviewText.Text = "Chọn yêu cầu để xem điểm dừng và lô hàng.";
            return;
        }
        PreviewText.Text = "Đang tải thông tin yêu cầu...";
        StartDate.SelectedDate = null;
        EndDate.SelectedDate = null;
        StartHour.Text = StartMinute.Text = EndHour.Text = EndMinute.Text = "";
        try
        {
            var preview = await _api.PreviewAsync(option.Source.Id);
            if (version != _previewVersion || !ReferenceEquals(RequestPicker.SelectedItem, option)) return;
            _preview = preview;
            SaveButton.IsEnabled = !_saving;
            PreviewText.Text = FormatPreview(_preview);
            if (_preview.RequestedPickupAt is { } pickup)
            {
                StartDate.SelectedDate = pickup.ToLocalTime().Date;
                SetTime(StartHour, StartMinute, pickup.ToLocalTime());
            }
            if (_preview.RequestedDeliveryAt is { } delivery)
            {
                EndDate.SelectedDate = delivery.ToLocalTime().Date;
                SetTime(EndHour, EndMinute, delivery.ToLocalTime());
            }
        }
        catch (Exception ex)
        {
            if (version == _previewVersion && ReferenceEquals(RequestPicker.SelectedItem, option)) ShowError(ex.Message);
        }
    }

    private async Task LoadEditingDetailAsync()
    {
        if (_editingId is not { } id || _loading || _saving) return;
        _detailReady = false;
        _loading = true;
        SaveButton.IsEnabled = ReloadDetailButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            var detail = await _api.GetAsync(id);
            _editing = detail.Trip;
            _detailReady = detail.CanEditPlannedTime && detail.Trip.Status == "WaitingAssignment";
            StartDate.SelectedDate = detail.Trip.PlannedStartAt.ToLocalTime().Date;
            SetTime(StartHour, StartMinute, detail.Trip.PlannedStartAt.ToLocalTime());
            EndDate.SelectedDate = detail.Trip.PlannedEndAt.ToLocalTime().Date;
            SetTime(EndHour, EndMinute, detail.Trip.PlannedEndAt.ToLocalTime());
            PreviewText.Text = $"Yêu cầu: {detail.Trip.RequestCode} — {detail.Trip.CustomerName}\n" +
                $"Trạng thái: {detail.Trip.Status}\n" +
                $"Điểm dừng: {detail.Stops.Count}, lô hàng: {detail.CargoLots.Count}.";
            if (!_detailReady) ShowError("Chuyến không còn đủ điều kiện sửa giờ trước phân công. Hãy đóng và tải lại danh sách.");
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            _loading = false;
            ReloadDetailButton.IsEnabled = true;
            SaveButton.IsEnabled = _detailReady;
        }
    }

    private async void ReloadDetail_Click(object sender, RoutedEventArgs e) => await LoadEditingDetailAsync();

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _saving || (_editingId is not null && !_detailReady)) return;
        if (_editingId is null && _preview is null)
        {
            ShowError("Hãy chọn một yêu cầu đủ điều kiện.");
            return;
        }
        if (!TryReadTime(StartDate, StartHour, StartMinute, out var start)
            || !TryReadTime(EndDate, EndHour, EndMinute, out var end)
            || start <= DateTimeOffset.UtcNow || end <= start)
        {
            ShowError("Chọn ngày và giờ hợp lệ: giờ 00–23, phút 00–59; bắt đầu ở tương lai và kết thúc sau bắt đầu.");
            return;
        }
        try
        {
            _saving = true;
            SaveButton.IsEnabled = false;
            RequestPicker.IsEnabled = ReloadDetailButton.IsEnabled = false;
            if (_editingId is null)
            {
                if (MessageBox.Show(this,
                    $"Tạo chuyến cho yêu cầu {_preview!.RequestCode}?\n" +
                    $"Dự kiến: {start.ToLocalTime():dd/MM/yyyy HH:mm} – {end.ToLocalTime():dd/MM/yyyy HH:mm}\n" +
                    "Chuyến sẽ ở trạng thái Chờ phân công.",
                    "Xác nhận tạo chuyến", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                await _api.CreateAsync(new CreateTripRequest(_preview.RequestId,
                    start, end, CustomerContactConfirmed.IsChecked == true, ContactNote.Text));
            }
            else
                await _api.UpdateTimeAsync(_editing!.Id,
                    new UpdateTripTimeRequest(start, end, _editing.RowVersion));
            DialogResult = true;
        }
        catch (AuthenticationApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            _detailReady = false;
            if (_editingId is null) _preview = null;
            ShowError(ex.Message + (_editingId is null
                ? " Chọn lại yêu cầu để tải dữ liệu mới trước khi thử lại."
                : " Dữ liệu nhập được giữ lại. Nhấn Tải lại chi tiết để đọc bản mới (giờ đang nhập sẽ được thay thế), kiểm tra rồi lưu lại."));
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            _saving = false;
            RequestPicker.IsEnabled = ReloadDetailButton.IsEnabled = true;
            SaveButton.IsEnabled = _editingId is null ? _preview is not null : _detailReady;
        }
    }

    private static void SetTime(ComboBox hour, ComboBox minute, DateTimeOffset value)
    {
        hour.Text = value.Hour.ToString("00", CultureInfo.InvariantCulture);
        minute.Text = value.Minute.ToString("00", CultureInfo.InvariantCulture);
    }

    private static void SetDateWatermark(DatePicker picker)
    {
        picker.ApplyTemplate();
        if (picker.Template.FindName("PART_TextBox", picker) is not DatePickerTextBox textBox) return;
        textBox.ApplyTemplate();
        if (textBox.Template.FindName("PART_Watermark", textBox) is ContentControl watermark)
            watermark.Content = "Chọn ngày";
    }

    private static bool TryReadTime(DatePicker date, ComboBox hour, ComboBox minute,
        out DateTimeOffset value)
    {
        value = default;
        if (date.SelectedDate is not { } day
            || !int.TryParse(hour.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(minute.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var m)
            || h is < 0 or > 23 || m is < 0 or > 59)
            return false;
        var local = day.Date.AddHours(h).AddMinutes(m);
        if (TimeZoneInfo.Local.IsInvalidTime(local)) return false;
        value = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        return true;
    }

    private static string FormatPreview(TripCreatePreviewResponse p)
    {
        var stops = string.Join("\n", p.Stops.Select(s =>
            $"  {s.SequenceNumber}. {(s.StopType == "Pickup" ? "Lấy" : "Giao")} — {s.Address}\n" +
            $"     Liên hệ: {s.ContactName} ({s.ContactPhone}); khung giờ: " +
            $"{s.WindowStartAt?.ToLocalTime():dd/MM HH:mm} – {s.WindowEndAt?.ToLocalTime():dd/MM HH:mm}" +
            (string.IsNullOrWhiteSpace(s.Note) ? "" : $"; ghi chú: {s.Note}")));
        var cargo = string.Join("\n", p.CargoLots.Select(c =>
            $"  • {c.CargoName} ({c.CargoCode}): {c.Quantity} {c.Unit}, {c.WeightKg} kg; " +
            $"điểm lấy #{p.Stops.FirstOrDefault(s => s.RequestStopId == c.PickupStopId)?.SequenceNumber}, " +
            $"điểm giao #{p.Stops.FirstOrDefault(s => s.RequestStopId == c.DeliveryStopId)?.SequenceNumber}"));
        return $"Yêu cầu: {p.RequestCode} — {p.CustomerName}\n" +
               $"Khách mong muốn lấy: {p.RequestedPickupAt?.ToLocalTime():dd/MM/yyyy HH:mm}\n" +
               $"Khách mong muốn giao: {p.RequestedDeliveryAt?.ToLocalTime():dd/MM/yyyy HH:mm}\n" +
               $"Tổng: {p.TotalWeightKg} kg, {p.TotalVolumeM3} m³\n\nĐiểm dừng:\n{stops}\n\nLô hàng:\n{cargo}";
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private sealed record RequestOption(EligibleTripRequestResponse Source)
    {
        public string Display => $"{Source.RequestCode} — {Source.CustomerName}";
    }
}
