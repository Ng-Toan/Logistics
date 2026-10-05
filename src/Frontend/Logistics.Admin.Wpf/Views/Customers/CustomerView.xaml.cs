using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Customers;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Customers;

public partial class CustomerView : UserControl
{
    private readonly ICustomerApiClient _customerApiClient;
    private bool _isLoading;

    public ObservableCollection<CustomerResponse> Customers { get; } = new();

    public CustomerView()
    {
        InitializeComponent();

        _customerApiClient =
            App.Services.GetRequiredService<ICustomerApiClient>();

        DataContext = this;
    }

    private async void CustomerView_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        await LoadCustomersAsync();
    }

    private async void AddCustomer_Click(
    object sender,
    RoutedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        var window = new CreateCustomerWindow
        {
            Owner = Window.GetWindow(this)
        };

        if (window.ShowDialog() == true)
        {
            await LoadCustomersAsync();
        }
    }

    private async void UpdateCustomer_Click(
    object sender,
    RoutedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        if (CustomersGrid.SelectedItem is not CustomerResponse customer)
        {
            MessageBox.Show(
                "Hãy chọn một Customer trong danh sách.",
                "Cập nhật Customer",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            return;
        }

        var window = new UpdateCustomerWindow(customer)
        {
            Owner = Window.GetWindow(this)
        };

        if (window.ShowDialog() == true)
        {
            await LoadCustomersAsync();
        }
    }

    private async void SendVerification_Click(
    object sender,
    RoutedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        if (CustomersGrid.SelectedItem is not CustomerResponse customer)
        {
            StatusText.Text = "Hãy chọn một Customer trong danh sách.";
            return;
        }

        if (!customer.IsActive)
        {
            StatusText.Text =
                "Customer đã ngừng sử dụng, không thể gửi email xác minh.";
            return;
        }

        if (customer.IsEmailVerified)
        {
            StatusText.Text =
                "Email của Customer đã được xác minh. Không cần gửi lại.";
            return;
        }

        var owner = Window.GetWindow(this);

        var confirmation = owner is not null
            ? MessageBox.Show(
                owner,
                $"Gửi email xác minh đến {customer.Email}?\n"
                + "Liên kết xác minh cũ sẽ bị vô hiệu.",
                "Gửi lại email xác minh",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question)
            : MessageBox.Show(
                $"Gửi email xác minh đến {customer.Email}?\n"
                + "Liên kết xác minh cũ sẽ bị vô hiệu.",
                "Gửi lại email xác minh",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        _isLoading = true;
        AddCustomerButton.IsEnabled = false;
        UpdateCustomerButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        SendVerificationButton.IsEnabled = false;
        SendVerificationButton.Content = "Đang gửi...";
        StatusText.Text = $"Đang gửi email xác minh đến {customer.Email}...";

        try
        {
            await _customerApiClient.SendVerificationEmailAsync(customer.Id);

            StatusText.Text =
                $"Brevo đã tiếp nhận email gửi đến {customer.Email}. "
                + "Hãy dùng email mới nhất. Sau khi xác minh, bấm Làm mới.";
        }
        catch (InvalidOperationException exception)
        {
            StatusText.Text = exception.Message;
        }
        catch (HttpRequestException)
        {
            StatusText.Text =
                "Kết nối bị lỗi. Chưa xác định được email đã gửi hay chưa. "
                + "Hãy kiểm tra hộp thư trước khi gửi lại.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text =
                "API phản hồi quá thời gian chờ. "
                + "Hãy kiểm tra hộp thư trước khi gửi lại.";
        }
        catch (Exception)
        {
            StatusText.Text =
                "Không hoàn tất thao tác gửi email. "
                + "Hãy kiểm tra backend và hộp thư.";
        }
        finally
        {
            _isLoading = false;
            AddCustomerButton.IsEnabled = true;
            UpdateCustomerButton.IsEnabled = true;
            RefreshButton.IsEnabled = true;
            SendVerificationButton.IsEnabled = true;
            SendVerificationButton.Content = "Gửi lại email xác minh";
        }
    }

    private async void Refresh_Click(
        object sender,
        RoutedEventArgs e)
    {
        await LoadCustomersAsync();
    }

    private async Task LoadCustomersAsync()
    {
        if (_isLoading)
        {
            return;
        }

        _isLoading = true;
        RefreshButton.IsEnabled = false;
        StatusText.Text = "Đang tải danh sách Customer...";

        try
        {
            var customers = await _customerApiClient.GetListAsync();

            Customers.Clear();

            foreach (var customer in customers)
            {
                Customers.Add(customer);
            }

            StatusText.Text = Customers.Count == 0
                ? "Chưa có Customer."
                : $"Đã tải {Customers.Count} Customer.";
        }
        catch (InvalidOperationException exception)
        {
            ShowLoadError(exception.Message);
        }
        catch (HttpRequestException)
        {
            ShowLoadError(
                "Không thể kết nối tới backend. "
                + "Hãy kiểm tra backend đang chạy.");
        }
        catch (OperationCanceledException)
        {
            ShowLoadError(
                "Tải danh sách quá thời gian chờ. Vui lòng thử lại.");
        }
        catch (System.Text.Json.JsonException)
        {
            ShowLoadError("Dữ liệu Customer từ API không hợp lệ.");
        }
        catch (Exception)
        {
            ShowLoadError("Không thể tải danh sách Customer.");
        }
        finally
        {
            _isLoading = false;
            RefreshButton.IsEnabled = true;
        }
    }

    private void ShowLoadError(string message)
    {
        StatusText.Text = Customers.Count > 0
            ? message + " Danh sách đang hiển thị là dữ liệu lần tải trước."
            : message;

        MessageBox.Show(
            message,
            "Không tải được Customer",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }
}