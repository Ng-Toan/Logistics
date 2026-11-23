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

    public CustomerResponse? CreatedCustomer { get; private set; }

    public CreateCustomerWindow()
    {
        InitializeComponent();

        _customerApiClient =
            App.Services.GetRequiredService<ICustomerApiClient>();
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
    }

    private async void Save_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_isSaving)
        {
            return;
        }

        PhoneErrorText.Text = CustomerValidation.PhoneError(PhoneBox.Text) ?? "";
        if (PhoneErrorText.Text.Length > 0) return;

        var selected = CustomerTypeBox.SelectedItem as ComboBoxItem;
        var customerType = selected?.Tag?.ToString() ?? "INDIVIDUAL";

        var request = new CreateCustomerRequest
        {
            CustomerName = CustomerNameBox.Text.Trim(),
            CustomerType = customerType,
            TaxCode = customerType == "BUSINESS"
                ? TaxCodeBox.Text.Trim()
                : null,
            Phone = PhoneBox.Text.Trim(),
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

            MessageBox.Show(
                result.Message,
                $"Khách hàng {result.Customer.CustomerCode}",
                MessageBoxButton.OK,
                result.VerificationEmailSent
                    ? MessageBoxImage.Information
                    : MessageBoxImage.Warning);

            _isSaving = false;
            DialogResult = true;
        }
        catch (InvalidOperationException exception)
        {
            ShowError(exception.Message);
        }
        catch (HttpRequestException)
        {
            ShowError(
                "Kết nối bị lỗi. Hãy làm mới danh sách để kiểm tra "
                + "khách hàng đã được tạo hay chưa trước khi thử lại.");
        }
        catch (OperationCanceledException)
        {
            ShowError(
                "API phản hồi quá thời gian chờ. Hãy làm mới danh sách "
                + "để kiểm tra khách hàng đã được tạo hay chưa trước khi thử lại.");
        }
        catch (Exception)
        {
            ShowError(
                "Không đọc được kết quả tạo khách hàng. "
                + "Hãy kiểm tra lại danh sách trước khi thử lại.");
        }
        finally
        {
            _isSaving = false;
            FormPanel.IsEnabled = true;
            SaveButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            SaveButton.Content = "Tạo khách hàng";
        }
    }

    private void ShowError(string message)
    {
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
