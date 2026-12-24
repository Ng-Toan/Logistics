using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Views.RegularCustomers;

internal sealed class SavedAddressEditorWindow : Window
{
    private readonly IRegularCustomerApiClient _regularApi;
    private readonly ITransportRequestApiClient _requestApi;
    private readonly IRequestStopLocationPicker _locationPicker;
    private readonly long _customerId;
    private readonly SavedAddressResponse? _existing;
    private readonly Guid _clientKey = Guid.NewGuid();
    private string? _locationToken;
    private decimal? _latitude;
    private decimal? _longitude;
    private bool _suppressAddressClear;
    private bool _saving;

    private readonly TextBox _labelBox = new() { Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _addressBox = new() { Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _coordText = new() { Foreground = System.Windows.Media.Brushes.SlateGray, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBox _contactNameBox = new() { Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _contactPhoneBox = new() { Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ComboBox _handlingCombo = new() { Height = 34 };
    private readonly ComboBox _stopTypeCombo = new() { Height = 34 };
    private readonly TextBox _noteBox = new() { Height = 64, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _errorText = new() { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _saveButton = new() { Content = "Lưu", Width = 110, Height = 36 };

    public bool OutcomeUnknown { get; private set; }
    public SavedAddressResponse? SavedAddress { get; private set; }

    public SavedAddressEditorWindow(
        IRegularCustomerApiClient regularApi,
        ITransportRequestApiClient requestApi,
        IRequestStopLocationPicker locationPicker,
        long customerId,
        SavedAddressResponse? existing)
    {
        _regularApi = regularApi;
        _requestApi = requestApi;
        _locationPicker = locationPicker;
        _customerId = customerId;
        _existing = existing;

        Title = existing is null ? "Thêm địa chỉ đã lưu" : $"Sửa địa chỉ {existing.Label}";
        Width = 540;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RegularCustomerDialogStyle.Apply(this, _handlingCombo, _stopTypeCombo);
        RegularCustomerDialogStyle.Button(_saveButton, "Checkmark24", primary: true);

        _handlingCombo.ItemsSource = HandlingProviderLabels.Choices;
        _handlingCombo.DisplayMemberPath = nameof(HandlingProviderChoice.Label);
        _handlingCombo.SelectedValuePath = nameof(HandlingProviderChoice.Code);
        RegularCustomerDialogStyle.StopChoice[] stopChoices = [new("", "Không đặt mặc định"), .. RegularCustomerDialogStyle.StopTypes];
        _stopTypeCombo.ItemsSource = stopChoices;
        _stopTypeCombo.DisplayMemberPath = nameof(RegularCustomerDialogStyle.StopChoice.Label);
        _stopTypeCombo.SelectedValuePath = nameof(RegularCustomerDialogStyle.StopChoice.Code);

        if (existing is not null)
        {
            _suppressAddressClear = true;
            _labelBox.Text = existing.Label;
            _addressBox.Text = existing.Address;
            _latitude = existing.Latitude;
            _longitude = existing.Longitude;
            _contactNameBox.Text = existing.ContactName;
            _contactPhoneBox.Text = existing.ContactPhone;
            _handlingCombo.SelectedValue = existing.DefaultHandlingProvider;
            _stopTypeCombo.SelectedValue = existing.DefaultStopType ?? "";
            _noteBox.Text = existing.Note ?? "";
            _coordText.Text = $"Tọa độ hiện tại: {existing.Latitude:0.######}, {existing.Longitude:0.######} (cần xác nhận lại bản đồ trước khi lưu sửa đổi).";
            _suppressAddressClear = false;
        }
        else
        {
            _handlingCombo.SelectedIndex = 0;
            _stopTypeCombo.SelectedIndex = 0;
            _coordText.Text = "Chưa xác nhận vị trí trên bản đồ.";
        }

        _addressBox.TextChanged += (_, _) =>
        {
            if (_suppressAddressClear) return;
            _locationToken = null;
            _coordText.Text = "Địa chỉ đã thay đổi — vui lòng xác nhận lại trên bản đồ.";
        };

        var mapButton = new Button { Content = "Chọn trên bản đồ", Height = 34, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(8, 0, 0, 0) };
        RegularCustomerDialogStyle.Button(mapButton, "Location24");
        mapButton.Click += PickMap_Click;

        var addrRow = new DockPanel();
        DockPanel.SetDock(mapButton, Dock.Right);
        addrRow.Children.Add(mapButton);
        addrRow.Children.Add(_addressBox);

        var form = new StackPanel { Margin = new Thickness(20) };
        form.Children.Add(new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        form.Children.Add(new TextBlock { Text = "Nhãn địa chỉ *", Margin = new Thickness(0, 0, 0, 4) });
        form.Children.Add(_labelBox);
        form.Children.Add(new TextBlock { Text = "Địa chỉ *", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(addrRow);
        form.Children.Add(_coordText);
        form.Children.Add(new TextBlock { Text = "Người liên hệ mặc định *", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(_contactNameBox);
        form.Children.Add(new TextBlock { Text = "Số điện thoại mặc định *", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(_contactPhoneBox);
        form.Children.Add(new TextBlock { Text = "Bên bốc/dỡ mặc định *", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(_handlingCombo);
        form.Children.Add(new TextBlock { Text = "Loại điểm mặc định (tùy chọn)", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(_stopTypeCombo);
        form.Children.Add(new TextBlock { Text = "Ghi chú", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(_noteBox);
        form.Children.Add(_errorText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancelButton = new Button { Content = "Hủy", Width = 86, Height = 36, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        RegularCustomerDialogStyle.Button(cancelButton, "Dismiss24");
        buttons.Children.Add(cancelButton);
        Closing += (_, args) => { if (_saving) args.Cancel = true; };
        _saveButton.Click += Save_Click;
        buttons.Children.Add(_saveButton);
        form.Children.Add(buttons);

        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private async void PickMap_Click(object sender, RoutedEventArgs e)
    {
        _errorText.Text = "";
        var stop = new RequestMapStop(
            _clientKey,
            _existing?.Id,
            "PICKUP",
            1,
            _addressBox.Text.Trim(),
            _latitude?.ToString(CultureInfo.InvariantCulture) ?? "",
            _longitude?.ToString(CultureInfo.InvariantCulture) ?? "",
            !string.IsNullOrWhiteSpace(_locationToken));

        var mapRequest = new RequestStopLocationRequest([stop], [], Guid.NewGuid().ToString("N"), _clientKey);
        await _locationPicker.PickAsync(mapRequest, this, async (selection, ct) =>
        {
            var picked = selection.Stops.FirstOrDefault(s => s.ClientKey == _clientKey);
            if (picked is null)
            {
                return new LocationSelectionOutcome(LocationSelectionStatus.Stale);
            }

            var confirmed = await _requestApi.ConfirmLocationAsync(new ConfirmRequestLocationRequest
            {
                ClientKey = _clientKey,
                Address = picked.Address,
                Latitude = picked.Latitude,
                Longitude = picked.Longitude
            }, ct);

            _suppressAddressClear = true;
            _addressBox.Text = picked.Address;
            _latitude = picked.Latitude;
            _longitude = picked.Longitude;
            _locationToken = confirmed.Token;
            _coordText.Text = $"Đã xác nhận bản đồ: {picked.Latitude:0.######}, {picked.Longitude:0.######}";
            _suppressAddressClear = false;
            return new LocationSelectionOutcome(LocationSelectionStatus.Applied, confirmed.IsInServiceArea);
        });
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || OutcomeUnknown) return;
        _errorText.Text = "";

        if (string.IsNullOrWhiteSpace(_locationToken) || _latitude is null || _longitude is null)
        {
            _errorText.Text = "Vui lòng chọn và xác nhận vị trí trên bản đồ trước khi lưu.";
            return;
        }

        _saving = true;
        _saveButton.IsEnabled = false;
        try
        {
            var stopType = _stopTypeCombo.SelectedValue as string;
            var request = new UpsertSavedAddressRequest
            {
                ClientKey = _clientKey,
                Label = _labelBox.Text.Trim(),
                Address = _addressBox.Text.Trim(),
                Latitude = _latitude,
                Longitude = _longitude,
                LocationConfirmationToken = _locationToken,
                DefaultContactName = _contactNameBox.Text.Trim(),
                DefaultContactPhone = _contactPhoneBox.Text.Trim(),
                DefaultHandlingProvider = (_handlingCombo.SelectedValue as string) ?? "CUSTOMER",
                DefaultStopType = string.IsNullOrWhiteSpace(stopType) ? null : stopType,
                Note = string.IsNullOrWhiteSpace(_noteBox.Text) ? null : _noteBox.Text.Trim(),
                RowVersion = _existing?.RowVersion
            };

            SavedAddress = _existing is null
                ? await _regularApi.CreateSavedAddressAsync(_customerId, request)
                : await _regularApi.UpdateSavedAddressAsync(_customerId, _existing.Id, request);
            _saving = false;
            DialogResult = true;
        }
        catch (AuthenticationApiException ex)
        {
            if (ex.OutcomeUnknown)
            {
                OutcomeUnknown = true;
                _errorText.Text = ex.Message + " Đóng hộp thoại và bấm Làm mới để đối chiếu trước khi thử lại.";
            }
            else
            {
                _errorText.Text = ex.Message;
            }
        }
        catch (Exception ex)
        {
            OutcomeUnknown = true;
            _errorText.Text = "Chưa rõ kết quả lưu địa chỉ: " + ex.Message;
        }
        finally
        {
            _saving = false;
            _saveButton.IsEnabled = !OutcomeUnknown;
        }
    }
}
