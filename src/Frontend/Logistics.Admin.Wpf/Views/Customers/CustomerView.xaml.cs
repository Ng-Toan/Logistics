using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Customers;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Customers;

public partial class CustomerView : UserControl
{
    private readonly ICustomerApiClient _customerApiClient;
    private bool _isLoading;
    private bool _outcomeUnknown;
    private readonly bool _isStaff;
    private bool _loaded;
    private bool _hasSnapshot;
    private string _requestedSearch = "";
    private string _appliedSearch = "";
    private string _previousSearch = "";
    private CancellationTokenSource? _loadCancellation;
    private int _loadRevision;
    private IReadOnlyList<CustomerResponse> _allCustomers = [];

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
            AdminFilters.Visibility = Visibility.Collapsed;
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
        _loaded = true;
        await LoadCustomersAsync();
    }

    private void CustomerView_Unloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        _loadRevision++;
        _loadCancellation?.Cancel();
        _loadCancellation = null;
        _isLoading = false;
    }

    private async void LookupSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await LoadCustomersAsync();
    }

    private async void LookupSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = LookupSearch.Text;
        var cleared = !string.IsNullOrWhiteSpace(_previousSearch) && string.IsNullOrWhiteSpace(text);
        _previousSearch = text;
        if (_loaded && cleared
            && (_requestedSearch.Length > 0 || _appliedSearch.Length > 0))
            await LoadCustomersAsync();
    }

    private void AdminFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded && !_isStaff && _hasSnapshot) ApplyAdminFilters();
    }

    private void ApplyAdminFilters()
    {
        var selected = (CustomersGrid.SelectedItem as CustomerResponse)?.Id;
        bool Matches(ComboBox filter, bool value) => filter.SelectedValue is not string wanted
            || wanted.Length == 0 || value == (wanted == "true");
        var filtered = _allCustomers.Where(customer =>
            (_appliedSearch.Length == 0
                || $"{customer.CustomerCode} {customer.CustomerName} {customer.Phone} {customer.Email}"
                    .Contains(_appliedSearch, StringComparison.CurrentCultureIgnoreCase))
            && Matches(ActiveFilter, customer.IsActive)
            && Matches(VerifiedFilter, customer.IsEmailVerified)
            && Matches(RegularFilter, customer.IsRegular)).ToArray();
        Customers.Clear();
        foreach (var customer in filtered) Customers.Add(customer);
        CustomersGrid.SelectedItem = filtered.FirstOrDefault(customer => customer.Id == selected);
        ShowResult(filtered.Length, $"Hiển thị {filtered.Length} / {_allCustomers.Count} khách hàng.");
    }

    private async void AddCustomer_Click(
    object sender,
    RoutedEventArgs e)
    {
        if (_isLoading || _outcomeUnknown)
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
        else if (window.OutcomeUnknown)
        {
            MarkOutcomeUnknown("Chưa rõ kết quả tạo khách hàng. Hãy bấm Làm mới để đối chiếu danh sách.");
        }
    }

    private async void UpdateCustomer_Click(
    object sender,
    RoutedEventArgs e)
    {
        if (_isStaff || _isLoading || _outcomeUnknown)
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
        else if (window.OutcomeUnknown)
        {
            MarkOutcomeUnknown("Chưa rõ kết quả cập nhật khách hàng. Hãy bấm Làm mới để đối chiếu danh sách.");
        }
    }

    private async void SendVerification_Click(
    object sender,
    RoutedEventArgs e)
    {
        if (_isStaff || _isLoading || _outcomeUnknown)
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
            if (exception.Data["OutcomeUnknown"] is true)
            {
                _outcomeUnknown = true;
                StatusText.Text = exception.Message + " Hãy bấm Làm mới để đối chiếu.";
            }
            else
            {
                StatusText.Text = exception.Message;
            }
        }
        catch (HttpRequestException)
        {
            _outcomeUnknown = true;
            StatusText.Text =
                "Kết nối bị lỗi. Chưa xác định được email đã gửi hay chưa. "
                + "Hãy kiểm tra hộp thư và bấm Làm mới trước khi gửi lại.";
        }
        catch (OperationCanceledException)
        {
            _outcomeUnknown = true;
            StatusText.Text =
                "API phản hồi quá thời gian chờ. "
                + "Hãy kiểm tra hộp thư và bấm Làm mới trước khi gửi lại.";
        }
        catch (Exception)
        {
            _outcomeUnknown = true;
            StatusText.Text =
                "Không hoàn tất thao tác gửi email. "
                + "Hãy kiểm tra backend, hộp thư và bấm Làm mới.";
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
        if (_isLoading && _loadCancellation is null)
        {
            return;
        }

        _loadCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        var revision = ++_loadRevision;
        var search = LookupSearch.Text.Trim();
        _requestedSearch = search;
        bool Current() => _loaded && revision == _loadRevision;
        _isLoading = true;
        UpdateAvailableActions();
        StatusText.Text = "Đang tải danh sách khách hàng…";
        EmptyState.Visibility = Visibility.Collapsed;

        try
        {
            if (_isStaff)
            {
                var lookup = await _customerApiClient.LookupAsync(search, cancellation.Token);
                if (!Current()) return;
                CustomersGrid.ItemsSource = lookup;
                _appliedSearch = search;
                _hasSnapshot = true;
                _outcomeUnknown = false;
                ShowResult(CustomersGrid.Items.Count, $"Tìm thấy {CustomersGrid.Items.Count} khách hàng (tối đa 50 kết quả).");
                return;
            }
            var customers = await _customerApiClient.GetListAsync(cancellation.Token);
            if (!Current()) return;
            _allCustomers = customers;
            _appliedSearch = search;
            _hasSnapshot = true;
            _outcomeUnknown = false;
            ApplyAdminFilters();
        }
        catch (InvalidOperationException exception)
        {
            if (Current()) ShowLoadError(exception.Message);
        }
        catch (HttpRequestException)
        {
            if (Current()) ShowLoadError(
                "Không thể kết nối tới backend. "
                + "Hãy kiểm tra backend đang chạy.");
        }
        catch (OperationCanceledException)
        {
            if (Current() && !cancellation.IsCancellationRequested) ShowLoadError(
                "Tải danh sách quá thời gian chờ. Vui lòng thử lại.");
        }
        catch (System.Text.Json.JsonException)
        {
            if (Current()) ShowLoadError("Dữ liệu khách hàng từ API không hợp lệ.");
        }
        catch (Exception)
        {
            if (Current()) ShowLoadError("Không thể tải danh sách khách hàng.");
        }
        finally
        {
            if (Current())
            {
                _loadCancellation = null;
                _isLoading = false;
                UpdateAvailableActions();
            }
        }
    }

    private void CustomersGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAvailableActions();

    private void UpdateAvailableActions()
    {
        var selected = CustomersGrid.SelectedItem as CustomerResponse;
        RefreshButton.IsEnabled = LookupButton.IsEnabled = !_isLoading;
        AddCustomerButton.IsEnabled = !_isLoading && !_outcomeUnknown;
        UpdateCustomerButton.IsEnabled = !_isLoading && !_outcomeUnknown && !_isStaff && selected is not null;
        SendVerificationButton.IsEnabled = !_isLoading && !_outcomeUnknown && !_isStaff
            && selected is { IsActive: true, IsEmailVerified: false };
    }

    private void MarkOutcomeUnknown(string message)
    {
        _outcomeUnknown = true;
        StatusText.Text = message;
        UpdateAvailableActions();
    }

    private void ShowResult(int count, string summary)
    {
        StatusText.Text = count == 0 ? "" : summary;
        EmptyState.Text = _isStaff || _allCustomers.Count > 0
            ? "Không tìm thấy khách hàng phù hợp." : "Chưa có khách hàng.";
        EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowLoadError(string message)
    {
        StatusText.Text = CustomersGrid.Items.Count > 0
            ? message + " Danh sách đang hiển thị là dữ liệu lần tải trước."
            : message;
    }
}
