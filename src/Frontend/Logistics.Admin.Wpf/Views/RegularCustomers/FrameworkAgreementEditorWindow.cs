using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.RegularCustomers;

namespace Logistics.Admin.Wpf.Views.RegularCustomers;

internal sealed class FrameworkAgreementEditorWindow : Window
{
    private readonly IRegularCustomerApiClient _api;
    private readonly long _customerId;
    private readonly FrameworkAgreementResponse? _existing;
    private readonly DatePicker _fromDate = new();
    private readonly TextBox _fromTime = new() { Width = 72, Height = 34, Text = "00:00", VerticalContentAlignment = VerticalAlignment.Center };
    private readonly DatePicker _toDate = new();
    private readonly TextBox _toTime = new() { Width = 72, Height = 34, Text = "23:59", VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ComboBox _vehicleCombo = new() { Height = 34, DisplayMemberPath = "Name", SelectedValuePath = "Id" };
    private readonly TextBox _termsBox = new() { Height = 96, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock _errorText = new() { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _saveButton = new() { Content = "Lưu", Width = 110, Height = 36, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0x63, 0xEB)), Foreground = System.Windows.Media.Brushes.White, BorderThickness = new Thickness(0) };
    private bool _saving;

    public bool OutcomeUnknown { get; private set; }
    public FrameworkAgreementResponse? SavedAgreement { get; private set; }

    public FrameworkAgreementEditorWindow(
        IRegularCustomerApiClient api,
        long customerId,
        FrameworkAgreementResponse? existing)
    {
        _api = api;
        _customerId = customerId;
        _existing = existing;

        Title = existing is null ? "Tạo hợp đồng nguyên tắc" : $"Sửa {existing.AgreementNumber}";
        Width = 520;
        Height = 470;
        MinWidth = 440;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xF7, 0xFB));

        var startLocal = (existing?.EffectiveFrom ?? DateTimeOffset.UtcNow).ToLocalTime();
        var endLocal = (existing?.EffectiveTo ?? DateTimeOffset.UtcNow.AddMonths(6)).ToLocalTime();
        _fromDate.SelectedDate = startLocal.Date;
        _fromTime.Text = startLocal.ToString("HH:mm", CultureInfo.InvariantCulture);
        _toDate.SelectedDate = endLocal.Date;
        _toTime.Text = endLocal.ToString("HH:mm", CultureInfo.InvariantCulture);
        _termsBox.Text = existing?.TermsSummary ?? string.Empty;

        var isDraft = existing is null || existing.Status == "DRAFT";
        _fromDate.IsEnabled = _fromTime.IsEnabled = isDraft;

        var form = new StackPanel { Margin = new Thickness(20) };
        form.Children.Add(new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        form.Children.Add(new TextBlock { Text = "Hiệu lực từ (giờ địa phương)", Margin = new Thickness(0, 0, 0, 4) });
        form.Children.Add(DateTimeRow(_fromDate, _fromTime));
        form.Children.Add(new TextBlock { Text = "Hiệu lực đến (giờ địa phương, độc quyền nửa mở)", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(DateTimeRow(_toDate, _toTime));
        form.Children.Add(new TextBlock { Text = "Loại xe mặc định", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(_vehicleCombo);
        form.Children.Add(new TextBlock { Text = "Tóm tắt điều khoản", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(_termsBox);
        form.Children.Add(_errorText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancelButton = new Button { Content = "Hủy", Width = 86, Height = 36, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        Closing += (_, args) => { if (_saving) args.Cancel = true; };
        _saveButton.Click += Save_Click;
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(_saveButton);
        form.Children.Add(buttons);

        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += async (_, _) => await LoadVehiclesAsync();
    }

    private static StackPanel DateTimeRow(DatePicker picker, TextBox timeBox)
    {
        picker.Width = 210;
        picker.Height = 34;
        picker.Margin = new Thickness(0, 0, 8, 0);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(picker);
        panel.Children.Add(timeBox);
        return panel;
    }

    private async Task LoadVehiclesAsync()
    {
        try
        {
            var vehicles = await _api.GetRoutePricingVehiclesAsync();
            var list = new List<RoutePricingVehicle>(vehicles);
            _vehicleCombo.ItemsSource = list;
            if (_existing?.DefaultVehicleTypeId is { } vtId)
            {
                _vehicleCombo.SelectedValue = vtId;
            }
        }
        catch (Exception ex)
        {
            _errorText.Text = "Không tải được danh sách xe mặc định: " + ex.Message;
        }
    }

    private static DateTimeOffset? Combine(DatePicker picker, string timeText)
    {
        if (picker.SelectedDate is not { } date) return null;
        if (!TimeSpan.TryParseExact(timeText.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var tod)) return null;
        return new DateTimeOffset(date.Date + tod, TimeZoneInfo.Local.GetUtcOffset(date.Date + tod)).ToUniversalTime();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || OutcomeUnknown) return;
        _errorText.Text = "";

        var from = Combine(_fromDate, _fromTime.Text);
        var to = Combine(_toDate, _toTime.Text);
        if (from is null || to is null)
        {
            _errorText.Text = "Vui lòng nhập ngày và giờ đúng định dạng HH:mm.";
            return;
        }
        if (to <= from)
        {
            _errorText.Text = "Thời điểm kết thúc hiệu lực phải sau thời điểm bắt đầu.";
            return;
        }

        _saving = true;
        _saveButton.IsEnabled = false;
        try
        {
            long? vehicleId = _vehicleCombo.SelectedValue is long id ? id : _existing?.DefaultVehicleTypeId;
            var terms = string.IsNullOrWhiteSpace(_termsBox.Text) ? null : _termsBox.Text.Trim();
            if (_existing is null)
            {
                SavedAgreement = await _api.CreateAgreementAsync(new CreateFrameworkAgreementRequest
                {
                    CustomerId = _customerId,
                    EffectiveFrom = from,
                    EffectiveTo = to,
                    DefaultVehicleTypeId = vehicleId,
                    TermsSummary = terms
                });
            }
            else
            {
                SavedAgreement = await _api.UpdateAgreementAsync(_existing.Id, new UpdateFrameworkAgreementRequest
                {
                    EffectiveFrom = _existing.Status == "DRAFT" ? from : null,
                    EffectiveTo = to,
                    DefaultVehicleTypeId = vehicleId,
                    TermsSummary = terms,
                    RowVersion = _existing.RowVersion
                });
            }

            _saving = false;
            DialogResult = true;
        }
        catch (AuthenticationApiException ex)
        {
            if (ex.OutcomeUnknown)
            {
                OutcomeUnknown = true;
                _errorText.Text = ex.Message + " Đóng hộp thoại và bấm Làm mới để đối chiếu trước khi lưu lại.";
            }
            else
            {
                _errorText.Text = ex.Message;
            }
        }
        catch (Exception ex)
        {
            OutcomeUnknown = true;
            _errorText.Text = "Chưa rõ kết quả lưu: " + ex.Message;
        }
        finally
        {
            _saving = false;
            _saveButton.IsEnabled = !OutcomeUnknown;
        }
    }
}
