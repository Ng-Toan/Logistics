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
    private readonly bool _isStaff;

    public ObservableCollection<CustomerResponse> Customers { get; } = new();

    public CustomerView()
        : this(
            App.Services.GetRequiredService<ICustomerApiClient>(),
            App.Services.GetRequiredService<IAuthenticationSession>())
    {
    }

    internal CustomerView(ICustomerApiClient customerApiClient, IAuthenticationSession session)
    {
        InitializeComponent();

        _customerApiClient = customerApiClient;

        _isStaff = WorkspaceAccess.IsStaff(session);
        if (_isStaff)
        {
            UpdateCustomerButton.Visibility = SendVerificationButton.Visibility = Visibility.Collapsed;
            LookupPanel.Visibility = Visibility.Visible;
            foreach (var column in CustomersGrid.Columns)
                column.Visibility = Visibility.Collapsed;

            LookupCodeColumn.Visibility = LookupNameColumn.Visibility = LookupPhoneColumn.Visibility = LookupEmailColumn.Visibility = LookupEligibilityColumn.Visibility = Visibility.Visible;
        }
        DataContext = this;
        UpdateAvailableActions();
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
        if (_isStaff || _isLoading)
        {
            return;
        }

        if (CustomersGrid.SelectedItem is not CustomerResponse customer)
        {
            MessageBox.Show(
                "Hãy chọn một khách hàng trong danh sách.",
                "Cập nhật khách hàng",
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
        if (_isStaff || _isLoading)
        {
            return;
        }

        if (CustomersGrid.SelectedItem is not CustomerResponse customer)
        {
            StatusText.Text = "Hãy chọn một khách hàng trong danh sách.";
            return;
        }

        if (!customer.IsActive)
        {
            StatusText.Text =
                "Khách hàng đã ngừng sử dụng, không thể gửi email xác minh.";
            return;
        }

        if (customer.IsEmailVerified)
        {
            StatusText.Text =
                "Email của khách hàng đã được xác minh. Không cần gửi lại.";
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
        UpdateAvailableActions();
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
            UpdateAvailableActions();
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
        UpdateAvailableActions();
        StatusText.Text = "Đang tải danh sách khách hàng…";
        EmptyState.Visibility = Visibility.Collapsed;

        try
        {
            if (_isStaff)
            {
                CustomersGrid.ItemsSource = await _customerApiClient.LookupAsync(LookupSearch.Text);
                ShowResult(CustomersGrid.Items.Count, $"Tìm thấy {CustomersGrid.Items.Count} khách hàng (tối đa 50 kết quả).");
                return;
            }
            var customers = await _customerApiClient.GetListAsync();

            Customers.Clear();

            foreach (var customer in customers)
            {
                Customers.Add(customer);
            }

            ShowResult(Customers.Count, $"Đã tải {Customers.Count} khách hàng.");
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
            ShowLoadError("Dữ liệu khách hàng từ API không hợp lệ.");
        }
        catch (Exception)
        {
            ShowLoadError("Không thể tải danh sách khách hàng.");
        }
        finally
        {
            _isLoading = false;
            UpdateAvailableActions();
        }
    }

    private void CustomersGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAvailableActions();

    private void UpdateAvailableActions()
    {
        var selected = CustomersGrid.SelectedItem as CustomerResponse;
        AddCustomerButton.IsEnabled = RefreshButton.IsEnabled = LookupButton.IsEnabled = !_isLoading;
        UpdateCustomerButton.IsEnabled = !_isLoading && !_isStaff && selected is not null;
        SendVerificationButton.IsEnabled = !_isLoading && !_isStaff
            && selected is { IsActive: true, IsEmailVerified: false };
    }

    private void ShowResult(int count, string summary)
    {
        StatusText.Text = count == 0 ? "" : summary;
        EmptyState.Text = _isStaff ? "Không tìm thấy khách hàng phù hợp." : "Chưa có khách hàng.";
        EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowLoadError(string message)
    {
        StatusText.Text = CustomersGrid.Items.Count > 0
            ? message + " Danh sách đang hiển thị là dữ liệu lần tải trước."
            : message;
    }
}