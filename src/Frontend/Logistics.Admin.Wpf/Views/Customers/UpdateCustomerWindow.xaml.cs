using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Customers;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Customers;

public partial class UpdateCustomerWindow : Window
{
    private readonly ICustomerApiClient _customerApiClient;
    private readonly CustomerResponse _originalCustomer;
    private bool _isSaving;

    public CustomerResponse? UpdatedCustomer { get; private set; }

    public UpdateCustomerWindow(CustomerResponse customer)
    {
        InitializeComponent();

        _customerApiClient =
            App.Services.GetRequiredService<ICustomerApiClient>();

        _originalCustomer = customer;

        HeadingText.Text = $"Cập nhật {customer.CustomerCode}";
        CustomerNameBox.Text = customer.CustomerName;

        CustomerTypeBox.SelectedIndex =
            customer.CustomerType == "BUSINESS" ? 1 : 0;

        TaxCodeBox.Text = customer.TaxCode ?? string.Empty;
        TaxCodeBox.IsEnabled = customer.CustomerType == "BUSINESS";

        PhoneBox.Text = customer.Phone;
        EmailBox.Text = customer.Email;
        ActivityStatusBox.SelectedIndex = customer.IsActive ? 0 : 1;
    }

    private void CustomerType_Changed(
        object sender,
        SelectionChangedEventArgs e)
    {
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

        PhoneErrorText.Text = CustomerValidation.PhoneChanged(_originalCustomer.Phone, PhoneBox.Text)
            ? CustomerValidation.PhoneError(PhoneBox.Text) ?? "" : "";
        if (PhoneErrorText.Text.Length > 0) return;

        var selected = CustomerTypeBox.SelectedItem as ComboBoxItem;
        var customerType = selected?.Tag?.ToString() ?? "INDIVIDUAL";

        var request = new UpdateCustomerRequest
        {
            CustomerName = CustomerNameBox.Text.Trim(),
            CustomerType = customerType,
            TaxCode = customerType == "BUSINESS"
                ? TaxCodeBox.Text.Trim()
                : null,
            Phone = PhoneBox.Text,
            Email = EmailBox.Text.Trim(),
            IsActive = ActivityStatusBox.SelectedIndex == 0,
            RowVersion = _originalCustomer.RowVersion
        };

        var validationResults =
            new List<System.ComponentModel.DataAnnotations.ValidationResult>();

        if (!Validator.TryValidateObject(
                request,
                new ValidationContext(request),
                validationResults,
                validateAllProperties: true))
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
        SaveButton.Content = "Đang lưu...";

        try
        {
            var result = await _customerApiClient.UpdateAsync(
                _originalCustomer.Id,
                request);

            UpdatedCustomer = result;

            var emailChanged = !string.Equals(
                _originalCustomer.Email.Trim(),
                request.Email,
                StringComparison.OrdinalIgnoreCase);

            var message = emailChanged
                ? "Đã cập nhật khách hàng. Email mới chưa được xác minh. "
                  + "Admin cần gửi email xác minh."
                : "Đã cập nhật khách hàng.";

            MessageBox.Show(
                message,
                "Cập nhật thành công",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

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
                "Kết nối bị lỗi. Hãy đóng form và làm mới danh sách "
                + "để kiểm tra kết quả trước khi thử lại.");
        }
        catch (OperationCanceledException)
        {
            ShowError(
                "API phản hồi quá thời gian chờ. Hãy đóng form "
                + "và làm mới danh sách để kiểm tra kết quả.");
        }
        catch (Exception)
        {
            ShowError(
                "Không đọc được kết quả cập nhật. "
                + "Hãy đóng form và làm mới danh sách.");
        }
        finally
        {
            _isSaving = false;
            FormPanel.IsEnabled = true;
            SaveButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            SaveButton.Content = "Lưu cập nhật";
        }
    }

    private void ShowError(string message)
    {
        if(message.Contains("Số điện thoại") || message.Contains("số điện thoại khách hàng")) PhoneErrorText.Text=message;
        MessageBox.Show(
            message,
            "Không hoàn tất cập nhật",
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
        e.Cancel = _isSaving;
    }
}
