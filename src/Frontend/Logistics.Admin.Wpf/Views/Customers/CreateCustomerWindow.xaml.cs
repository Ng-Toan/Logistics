using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Customers;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Customers;

public partial class CreateCustomerWindow : Window
{
    private readonly ICustomerApiClient _customerApiClient;
    private bool _isSaving;
    private string? _emailInUse;
    private const string DuplicateEmailMessage = "Email này đã được sử dụng cho khách hàng khác. Vui lòng nhập email khác.";

    public bool OutcomeUnknown { get; private set; }
    public CustomerResponse? CreatedCustomer { get; private set; }

    public CreateCustomerWindow() : this(App.Services.GetRequiredService<ICustomerApiClient>()) { }

    public CreateCustomerWindow(ICustomerApiClient customerApiClient)
    {
        InitializeComponent();

        _customerApiClient = customerApiClient;
        EmailBox.LostFocus += (_, _) => EmailErrorText.Text = EmailError() ?? "";
        CustomerNameBox.TextChanged += (_, _) => { if (CustomerNameErrorText.Text.Length > 0) CustomerNameErrorText.Text = CustomerValidation.NameError(CustomerNameBox.Text) ?? ""; };
        PhoneBox.TextChanged += (_, _) => { if (PhoneErrorText.Text.Length > 0) PhoneErrorText.Text = CustomerValidation.PhoneError(PhoneBox.Text) ?? ""; };
        EmailBox.TextChanged += (_, _) => { if (EmailErrorText.Text.Length > 0) EmailErrorText.Text = EmailError() ?? ""; };
        TaxCodeBox.TextChanged += (_, _) => { if (TaxCodeErrorText.Text.Length > 0) TaxCodeErrorText.Text = CustomerValidation.TaxCodeError(CustomerType(), TaxCodeBox.Text) ?? ""; };
    }

    private void CustomerType_Changed(
        object sender,
        SelectionChangedEventArgs e)
    {
        // Sự kiện có thể chạy khi XAML chưa tạo xong TaxCodeBox.
        if (TaxCodeBox is null)
        {
            return;
        }

        var selected = CustomerTypeBox.SelectedItem as ComboBoxItem;
        var isBusiness = selected?.Tag?.ToString() == "BUSINESS";

        TaxCodeBox.IsEnabled = isBusiness;

        if (!isBusiness)
        {
            TaxCodeBox.Clear();
        }
        if (TaxCodeErrorText != null) TaxCodeErrorText.Text = "";
    }

    private string CustomerType() => (CustomerTypeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "INDIVIDUAL";

    private string? EmailError() => CustomerValidation.EmailError(EmailBox.Text)
        ?? (_emailInUse != null && string.Equals(_emailInUse, EmailBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)
            ? DuplicateEmailMessage : null);

    private bool ValidateFields()
    {
        CustomerNameErrorText.Text = CustomerValidation.NameError(CustomerNameBox.Text) ?? "";
        TaxCodeErrorText.Text = CustomerValidation.TaxCodeError(CustomerType(), TaxCodeBox.Text) ?? "";
        PhoneErrorText.Text = CustomerValidation.PhoneError(PhoneBox.Text) ?? "";
        EmailErrorText.Text = EmailError() ?? "";
        var first = new[] { (CustomerNameBox, CustomerNameErrorText), (TaxCodeBox, TaxCodeErrorText), (PhoneBox, PhoneErrorText), (EmailBox, EmailErrorText) }
            .FirstOrDefault(pair => pair.Item2.Text.Length > 0);
        if (first.Item1 == null) return true;
        first.Item1.BringIntoView(); first.Item1.Focus(); return false;
    }

    private async void Save_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_isSaving || OutcomeUnknown)
        {
            return;
        }

        if (!ValidateFields()) return;

        var selected = CustomerTypeBox.SelectedItem as ComboBoxItem;
        var customerType = selected?.Tag?.ToString() ?? "INDIVIDUAL";

        var request = new CreateCustomerRequest
        {
            CustomerName = CustomerNameBox.Text.Trim(),
            CustomerType = customerType,
            TaxCode = customerType == "BUSINESS"
                ? TaxCodeBox.Text.Trim()
                : null,
            Phone = CustomerValidation.NormalizePhone(PhoneBox.Text),
            Email = EmailBox.Text.Trim()
        };

        var validationResults =
            new List<System.ComponentModel.DataAnnotations.ValidationResult>();

        var isValid = Validator.TryValidateObject(
            request,
            new ValidationContext(request),
            validationResults,
            validateAllProperties: true);

        if (!isValid)
        {
            MessageBox.Show(
                string.Join(
                    Environment.NewLine,
                    validationResults.Select(result => result.ErrorMessage)),
                "Kiểm tra thông tin",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        _isSaving = true;
        FormPanel.IsEnabled = false;
        SaveButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        SaveButton.Content = "Đang tạo...";

        try
        {
            var result = await _customerApiClient.CreateAsync(request);

            CreatedCustomer = result.Customer;

            new CustomerCreatedWindow(result) { Owner = this }.ShowDialog();

            _isSaving = false;
            DialogResult = true;
        }
        catch (InvalidOperationException exception)
        {
            if (exception.Data["OutcomeUnknown"] is true)
            {
                OutcomeUnknown = true;
                ShowError(exception.Message + " Hãy đóng cửa sổ và bấm Làm mới để đối chiếu danh sách trước khi tạo lại.");
            }
            else
            {
                ShowError(exception.Message);
            }
        }
        catch (HttpRequestException)
        {
            OutcomeUnknown = true;
            ShowError(
                "Kết nối bị lỗi. Hãy đóng cửa sổ và làm mới danh sách để kiểm tra "
                + "khách hàng đã được tạo hay chưa trước khi thử lại.");
        }
        catch (OperationCanceledException)
        {
            OutcomeUnknown = true;
            ShowError(
                "API phản hồi quá thời gian chờ. Hãy đóng cửa sổ và làm mới danh sách "
                + "để kiểm tra khách hàng đã được tạo hay chưa trước khi thử lại.");
        }
        catch (Exception)
        {
            OutcomeUnknown = true;
            ShowError(
                "Không đọc được kết quả tạo khách hàng. "
                + "Hãy đóng cửa sổ và kiểm tra lại danh sách trước khi thử lại.");
        }
        finally
        {
            _isSaving = false;
            FormPanel.IsEnabled = !OutcomeUnknown;
            SaveButton.IsEnabled = !OutcomeUnknown;
            CancelButton.IsEnabled = true;
            SaveButton.Content = "Tạo khách hàng";
            if (!OutcomeUnknown && _emailInUse != null && EmailErrorText.Text.Length > 0)
            {
                EmailBox.BringIntoView();
                EmailBox.Focus();
                EmailBox.SelectAll();
            }
        }
    }

    private void ShowError(string message)
    {
        if (string.Equals(message.Trim(), "Email đã được sử dụng.", StringComparison.OrdinalIgnoreCase))
        {
            _emailInUse = EmailBox.Text.Trim();
            EmailErrorText.Text = DuplicateEmailMessage;
            return;
        }
        if(message.Contains("Số điện thoại") || message.Contains("số điện thoại khách hàng")) PhoneErrorText.Text=message;
        MessageBox.Show(
            message,
            "Không hoàn tất thao tác",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void Cancel_Click(
        object sender,
        RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Window_Closing(
        object? sender,
        CancelEventArgs e)
    {
        // Chờ nhận kết quả để tránh đóng form giữa lúc đang tạo.
        e.Cancel = _isSaving;
    }
}
