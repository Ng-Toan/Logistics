using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.Staff;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Views.RegularCustomers;

internal sealed class CreateFromTemplateWindow : Window
{
    private const int MaxCustomerSuggestions = 8;
    private const int SearchDebounceMs = 220;

    internal sealed record CustomerSuggestion(CustomerLookupItem Customer)
    {
        public string DisplayText => FormatCustomer(Customer);

        public override string ToString() => DisplayText;
    }

    private readonly IRegularCustomerApiClient _regularApi;
    private readonly ITransportRequestApiClient _requestApi;
    private readonly ICustomerApiClient _customerApi;
    private readonly long? _preselectedCustomerId;
    private readonly long? _preselectedTemplateId;
    private long? _selectedCustomerId;
    private string? _selectedCustomerDisplay;
    private bool _suppressCustomerTextChanged;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _templateLoadCts;

    private readonly ComboBox _customerCombo = new()
    {
        Height = 34,
        IsEditable = true,
        IsTextSearchEnabled = false,
        StaysOpenOnEdit = true,
        MaxDropDownHeight = 200,
        DisplayMemberPath = nameof(CustomerSuggestion.DisplayText),
        VerticalContentAlignment = VerticalAlignment.Center
    };

    private readonly TextBlock _customerHintText = new()
    {
        Text = "Gõ mã hoặc tên khách quen (vd: Tuấn) để hiện gợi ý.",
        Foreground = System.Windows.Media.Brushes.SlateGray,
        FontSize = 11.5,
        Margin = new Thickness(0, 3, 0, 0)
    };

    private readonly ComboBox _templateCombo = new() { Height = 34, DisplayMemberPath = "TemplateName", SelectedValuePath = "Id" };
    private readonly DatePicker _pickupDate = new() { Width = 180, Height = 34 };
    private readonly TextBox _pickupTime = new() { Width = 70, Height = 34, Text = "08:00", Margin = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly DatePicker _deliveryDate = new() { Width = 180, Height = 34 };
    private readonly TextBox _deliveryTime = new() { Width = 70, Height = 34, Text = "12:00", Margin = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly CheckBox _useFrameworkCheck = new() { Content = "Áp dụng Hợp đồng nguyên tắc (nếu đang hiệu lực)", Margin = new Thickness(0, 10, 0, 4) };
    private readonly TextBox _noteBox = new() { Height = 64, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _errorText = new() { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _createButton = new() { Content = "Tạo đơn nháp", Width = 128, Height = 36, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0x63, 0xEB)), Foreground = System.Windows.Media.Brushes.White, BorderThickness = new Thickness(0) };
    private readonly Button _cancelButton = new() { Content = "Hủy", Width = 86, Height = 36, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
    private bool _saving;

    public bool OutcomeUnknown { get; private set; }
    public TransportRequestDetailResponse? CreatedRequest { get; private set; }

    public CreateFromTemplateWindow(
        IRegularCustomerApiClient regularApi,
        ITransportRequestApiClient requestApi,
        ICustomerApiClient customerApi,
        long? customerId,
        long? templateId,
        bool hasActiveAgreement,
        string? preselectedCustomerDisplay = null)
    {
        _regularApi = regularApi;
        _requestApi = requestApi;
        _customerApi = customerApi;
        _preselectedCustomerId = customerId;
        _preselectedTemplateId = templateId;
        _selectedCustomerId = customerId;
        _selectedCustomerDisplay = preselectedCustomerDisplay;

        Title = "Tạo đơn từ mẫu vận chuyển";
        Width = 480;
        Height = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xF7, 0xFB));

        if (customerId.HasValue)
        {
            _suppressCustomerTextChanged = true;
            _customerCombo.Text = string.IsNullOrWhiteSpace(preselectedCustomerDisplay)
                ? customerId.Value.ToString(CultureInfo.InvariantCulture)
                : preselectedCustomerDisplay;
            _customerCombo.IsEnabled = false;
            _customerHintText.Visibility = Visibility.Collapsed;
            _suppressCustomerTextChanged = false;
        }
        else
        {
            _customerCombo.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(CustomerCombo_TextChanged));
            _customerCombo.SelectionChanged += CustomerCombo_SelectionChanged;
        }

        _useFrameworkCheck.IsChecked = hasActiveAgreement;
        _templateCombo.SelectionChanged += (_, _) =>
        {
            if (_templateCombo.SelectedItem is OrderTemplateSummaryResponse tpl)
            {
                _useFrameworkCheck.IsChecked = tpl.UseFrameworkAgreementByDefault;
            }
        };
        Closing += (_, args) =>
        {
            if (_saving)
            {
                args.Cancel = true;
            }
        };
        Closed += (_, _) =>
        {
            _searchCts?.Cancel();
            _searchCts?.Dispose();
            _templateLoadCts?.Cancel();
            _templateLoadCts?.Dispose();
        };

        _pickupDate.SelectedDate = DateTime.Today.AddDays(1);
        _deliveryDate.SelectedDate = DateTime.Today.AddDays(1);

        var pickupRow = new StackPanel { Orientation = Orientation.Horizontal };
        pickupRow.Children.Add(_pickupDate);
        pickupRow.Children.Add(_pickupTime);

        var deliveryRow = new StackPanel { Orientation = Orientation.Horizontal };
        deliveryRow.Children.Add(_deliveryDate);
        deliveryRow.Children.Add(_deliveryTime);

        var form = new StackPanel { Margin = new Thickness(20) };
        form.Children.Add(new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        form.Children.Add(new TextBlock { Text = "Khách hàng quen *", Margin = new Thickness(0, 0, 0, 4) });
        form.Children.Add(_customerCombo);
        form.Children.Add(_customerHintText);
        form.Children.Add(new TextBlock { Text = "Mẫu vận chuyển *", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(_templateCombo);
        form.Children.Add(new TextBlock { Text = "Thời gian lấy dự kiến (tùy chọn)", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(pickupRow);
        form.Children.Add(new TextBlock { Text = "Thời gian giao dự kiến (tùy chọn)", Margin = new Thickness(0, 10, 0, 4) });
        form.Children.Add(deliveryRow);
        form.Children.Add(_useFrameworkCheck);
        form.Children.Add(new TextBlock { Text = "Ghi chú", Margin = new Thickness(0, 6, 0, 4) });
        form.Children.Add(_noteBox);
        form.Children.Add(_errorText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(_cancelButton);
        _createButton.Click += Create_Click;
        buttons.Children.Add(_createButton);
        form.Children.Add(buttons);

        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += async (_, _) =>
        {
            if (_preselectedCustomerId.HasValue)
            {
                await LoadTemplatesAsync(_preselectedCustomerId.Value);
            }
        };
    }

    internal static string FormatCustomer(CustomerLookupItem customer)
        => string.IsNullOrWhiteSpace(customer.Code)
            ? customer.Name
            : $"{customer.Code} · {customer.Name}";

    internal static IReadOnlyList<CustomerSuggestion> BuildSuggestions(IEnumerable<CustomerLookupItem> items)
        => items
            .Where(c => c.IsRegular)
            .Take(MaxCustomerSuggestions)
            .Select(c => new CustomerSuggestion(c))
            .ToList();

    private async void CustomerCombo_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressCustomerTextChanged || _preselectedCustomerId.HasValue)
        {
            return;
        }

        var query = _customerCombo.Text.Trim();
        if (_selectedCustomerDisplay is not null && string.Equals(query, _selectedCustomerDisplay, StringComparison.Ordinal))
        {
            return;
        }

        _selectedCustomerId = null;
        _selectedCustomerDisplay = null;
        _templateCombo.ItemsSource = null;
        _errorText.Text = "";

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;

        if (string.IsNullOrWhiteSpace(query))
        {
            _customerCombo.ItemsSource = null;
            _customerCombo.IsDropDownOpen = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _searchCts = cts;
        try
        {
            await Task.Delay(SearchDebounceMs, cts.Token);
            var items = await _customerApi.LookupAsync(query, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            var suggestions = BuildSuggestions(items);
            _suppressCustomerTextChanged = true;
            try
            {
                _customerCombo.ItemsSource = suggestions;
                _customerCombo.Text = query;
                _customerCombo.IsDropDownOpen = suggestions.Count > 0;
                if (_customerCombo.Template.FindName("PART_EditableTextBox", _customerCombo) is TextBox editableBox)
                {
                    editableBox.CaretIndex = editableBox.Text.Length;
                }
            }
            finally
            {
                _suppressCustomerTextChanged = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _errorText.Text = ex.Message;
        }
    }

    private async void CustomerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCustomerTextChanged || _customerCombo.SelectedItem is not CustomerSuggestion suggestion)
        {
            return;
        }

        _searchCts?.Cancel();
        _selectedCustomerId = suggestion.Customer.Id;
        _selectedCustomerDisplay = suggestion.DisplayText;
        _useFrameworkCheck.IsChecked = suggestion.Customer.ActiveFrameworkAgreementId.HasValue;
        _errorText.Text = "";

        _suppressCustomerTextChanged = true;
        try
        {
            _customerCombo.Text = suggestion.DisplayText;
            _customerCombo.IsDropDownOpen = false;
        }
        finally
        {
            _suppressCustomerTextChanged = false;
        }

        await LoadTemplatesAsync(suggestion.Customer.Id);
    }

    private async Task LoadTemplatesAsync(long customerId)
    {
        _templateLoadCts?.Cancel();
        _templateLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _templateLoadCts = cts;

        try
        {
            var templates = await _regularApi.GetTemplatesAsync(customerId, includeInactive: false, cts.Token);
            if (cts.IsCancellationRequested || _selectedCustomerId != customerId)
            {
                return;
            }

            _templateCombo.ItemsSource = new List<OrderTemplateSummaryResponse>(templates);
            if (_preselectedTemplateId.HasValue)
            {
                _templateCombo.SelectedValue = _preselectedTemplateId.Value;
            }
            else if (templates.Count > 0)
            {
                _templateCombo.SelectedIndex = 0;
            }
            else
            {
                _errorText.Text = "Khách hàng này chưa có mẫu vận chuyển đang hoạt động.";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _errorText.Text = ex.Message;
        }
    }

    internal static DateTimeOffset? Combine(DateTime? selectedDate, string timeText)
    {
        if (selectedDate is not { } date) return null;
        if (!TimeSpan.TryParseExact(timeText.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var tod)) return null;
        return new DateTimeOffset(date.Date + tod, TimeZoneInfo.Local.GetUtcOffset(date.Date + tod)).ToUniversalTime();
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || OutcomeUnknown) return;
        _errorText.Text = "";

        if (_selectedCustomerId is not long customerId || customerId <= 0 || _templateCombo.SelectedValue is not long templateId)
        {
            _errorText.Text = "Vui lòng chọn khách hàng quen từ gợi ý và chọn mẫu vận chuyển.";
            return;
        }

        if (App.Services.GetRequiredService<IAuthenticationSession>().AccountId is not long accountId)
        {
            _errorText.Text = "Vui lòng đăng nhập lại.";
            return;
        }

        var store = App.Services.GetRequiredService<PendingTemplateOrders>();
        PendingTemplateOrders.Entry? previous;
        try { previous = store.Read(accountId, customerId, templateId); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _errorText.Text = "Không đọc được lệnh tạo đơn đã lưu. Hãy đối chiếu yêu cầu vận chuyển trước khi tiếp tục.";
            return;
        }

        CreateTransportRequestFromTemplateRequest command;
        if (previous is not null)
        {
            // The server keeps the idempotency key for 30 days. Leave a margin for clock skew.
            if (previous.SavedAt <= DateTimeOffset.UtcNow.AddDays(-29))
            {
                _errorText.Text = "Lệnh cũ đã quá hạn thử lại an toàn. Hãy đối chiếu danh sách yêu cầu vận chuyển.";
                return;
            }
            command = previous.Command;
            var customerLabel = string.IsNullOrWhiteSpace(_selectedCustomerDisplay)
                ? customerId.ToString(CultureInfo.InvariantCulture)
                : _selectedCustomerDisplay;
            if (MessageBox.Show(this,
                $"Chưa rõ kết quả lần tạo trước cho khách {customerLabel}, mẫu {templateId}. " +
                "Gửi lại đúng lệnh cũ để lấy kết quả? Các thay đổi trên màn hình này sẽ không được gửi.",
                "Đối chiếu đơn nháp", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }
        else
        {
            var pickup = Combine(_pickupDate.SelectedDate, _pickupTime.Text);
            var delivery = Combine(_deliveryDate.SelectedDate, _deliveryTime.Text);
            if ((_pickupDate.SelectedDate.HasValue && pickup is null) ||
                (_deliveryDate.SelectedDate.HasValue && delivery is null))
            {
                _errorText.Text = "Ngày đã chọn cần giờ hợp lệ theo định dạng HH:mm (00:00–23:59).";
                return;
            }
            command = new CreateTransportRequestFromTemplateRequest
            {
                CustomerId = customerId,
                TemplateId = templateId,
                RequestedPickupAt = pickup,
                RequestedDeliveryAt = delivery,
                UseFrameworkAgreement = _useFrameworkCheck.IsChecked == true,
                Note = string.IsNullOrWhiteSpace(_noteBox.Text) ? null : _noteBox.Text.Trim(),
                CommandId = Guid.NewGuid()
            };
            try { store.Save(accountId, customerId, templateId, new(DateTimeOffset.UtcNow, command)); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                _errorText.Text = "Không lưu được lệnh tạo đơn để thử lại an toàn. Hãy tải lại hoặc đóng cửa sổ rồi mở lại.";
                return;
            }
        }

        _saving = true;
        _createButton.IsEnabled = false;
        _cancelButton.IsEnabled = false;
        try
        {
            CreatedRequest = await _requestApi.CreateFromTemplateAsync(command);
            RemovePending();
            _saving = false;
            DialogResult = true;
        }
        catch (AuthenticationApiException ex)
        {
            if (ex.OutcomeUnknown)
            {
                OutcomeUnknown = true;
                _errorText.Text = ex.Message + " Kiểm tra danh sách Yêu cầu vận chuyển trước khi gửi lại.";
            }
            else
            {
                if (previous is null) RemovePending();
                _errorText.Text = ex.Message;
            }
        }
        catch (Exception ex)
        {
            OutcomeUnknown = true;
            _errorText.Text = "Chưa rõ kết quả tạo đơn: " + ex.Message;
        }
        finally
        {
            _saving = false;
            _cancelButton.IsEnabled = true;
            _createButton.IsEnabled = !OutcomeUnknown;
        }

        void RemovePending()
        {
            try { store.Remove(accountId, customerId, templateId, command.CommandId); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                // An undeleted receipt can only replay the same command.
                System.Diagnostics.Trace.TraceWarning("Could not remove the template order retry entry.");
            }
        }
    }
}
