using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.RegularCustomers;

public partial class RegularCustomerView : UserControl
{
    private readonly RegularCustomerViewModel _vm;
    private readonly IRegularCustomerApiClient _regularApi;
    private readonly ITransportRequestApiClient _requestApi;
    private readonly IRequestStopLocationPicker _locationPicker;
    private string _previousSearch = "";

    public RegularCustomerView() : this(
        App.Services.GetRequiredService<RegularCustomerViewModel>(),
        App.Services.GetRequiredService<IRegularCustomerApiClient>(),
        App.Services.GetRequiredService<ITransportRequestApiClient>(),
        App.Services.GetRequiredService<IRequestStopLocationPicker>())
    {
    }

    public RegularCustomerView(
        RegularCustomerViewModel viewModel,
        IRegularCustomerApiClient regularApi,
        ITransportRequestApiClient requestApi,
        IRequestStopLocationPicker locationPicker)
    {
        InitializeComponent();
        DataContext = _vm = viewModel;
        _regularApi = regularApi;
        _requestApi = requestApi;
        _locationPicker = locationPicker;
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        if (_vm.Customers.Count == 0)
        {
            await _vm.LoadCustomersAsync();
        }
    }

    private void View_Unloaded(object sender, RoutedEventArgs e) => _vm.Dispose();

    private async void CustomerSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        CustomerSearchBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        await _vm.LoadCustomersAsync();
    }

    private async void CustomerSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = CustomerSearchBox.Text;
        var cleared = !string.IsNullOrWhiteSpace(_previousSearch) && string.IsNullOrWhiteSpace(text);
        _previousSearch = text;
        if (!IsLoaded || !cleared) return;
        CustomerSearchBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        await _vm.LoadCustomersAsync();
    }

    private async void CreateAgreement_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedCustomer is not { } customer || !_vm.CanMutate) return;
        var dialog = new FrameworkAgreementEditorWindow(_regularApi, customer.Id, null) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await _vm.LoadCustomerDataAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            _vm.RegisterOutcomeUnknown("Chưa rõ kết quả lưu hợp đồng nguyên tắc. Hãy bấm Làm mới để đối chiếu.");
        }
    }

    private async void EditAgreement_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedCustomer is not { } customer || _vm.SelectedAgreement is not { } agreement || !_vm.CanEditAgreement) return;
        var dialog = new FrameworkAgreementEditorWindow(_regularApi, customer.Id, agreement) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await _vm.LoadCustomerDataAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            _vm.RegisterOutcomeUnknown("Chưa rõ kết quả cập nhật hợp đồng nguyên tắc. Hãy bấm Làm mới để đối chiếu.");
        }
    }

    private async void ActivateAgreement_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedAgreement is not { } a) return;
        await _vm.ExecuteAgreementActionAsync(() => _regularApi.ActivateAgreementAsync(a.Id, a.RowVersion), "Đã kích hoạt hợp đồng nguyên tắc.");
    }

    private async void SuspendAgreement_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedAgreement is not { } a) return;
        var reason = PromptReason("Tạm ngưng hợp đồng nguyên tắc", "Nhập lý do tạm ngưng (tối thiểu 3 ký tự):");
        if (string.IsNullOrWhiteSpace(reason)) return;
        await _vm.ExecuteAgreementActionAsync(() => _regularApi.SuspendAgreementAsync(a.Id, a.RowVersion, reason), "Đã tạm ngưng hợp đồng nguyên tắc.");
    }

    private async void ResumeAgreement_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedAgreement is not { } a) return;
        await _vm.ExecuteAgreementActionAsync(() => _regularApi.ResumeAgreementAsync(a.Id, a.RowVersion), "Đã khôi phục hợp đồng nguyên tắc.");
    }

    private async void TerminateAgreement_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedAgreement is not { } a) return;
        var reason = PromptReason("Chấm dứt hợp đồng nguyên tắc", "Nhập lý do chấm dứt (không thể hoàn tác):");
        if (string.IsNullOrWhiteSpace(reason)) return;
        await _vm.ExecuteAgreementActionAsync(() => _regularApi.TerminateAgreementAsync(a.Id, a.RowVersion, reason), "Đã chấm dứt hợp đồng nguyên tắc.");
    }

    private async void MarkExpired_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedAgreement is not { } a) return;
        await _vm.ExecuteAgreementActionAsync(() => _regularApi.MarkAgreementExpiredAsync(a.Id, a.RowVersion), "Đã đánh dấu hợp đồng nguyên tắc hết hạn.");
    }

    private async void CreateAddress_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedCustomer is not { } customer || !_vm.CanMutate) return;
        var dialog = new SavedAddressEditorWindow(_regularApi, _requestApi, _locationPicker, customer.Id, null) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await _vm.LoadCustomerDataAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            _vm.RegisterOutcomeUnknown("Chưa rõ kết quả lưu địa chỉ. Hãy bấm Làm mới để đối chiếu.");
        }
    }

    private async void EditAddress_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedCustomer is not { } customer || _vm.SelectedAddress is not { } address || !_vm.CanEditAddress) return;
        var dialog = new SavedAddressEditorWindow(_regularApi, _requestApi, _locationPicker, customer.Id, address) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await _vm.LoadCustomerDataAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            _vm.RegisterOutcomeUnknown("Chưa rõ kết quả cập nhật địa chỉ. Hãy bấm Làm mới để đối chiếu.");
        }
    }

    private async void DeactivateAddress_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedAddress is null) return;
        if (MessageBox.Show(Window.GetWindow(this), "Ngừng sử dụng địa chỉ đã lưu này?", "Xác nhận", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await _vm.DeactivateAddressAsync();
    }

    private async void CreateTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedCustomer is not { } customer || !_vm.CanMutate) return;
        var dialog = new OrderTemplateEditorWindow(_regularApi, _requestApi, _locationPicker, customer.Id, null) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await _vm.LoadCustomerDataAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            _vm.RegisterOutcomeUnknown("Chưa rõ kết quả tạo mẫu. Hãy bấm Làm mới để đối chiếu.");
        }
    }

    private async void EditTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedCustomer is not { } customer || _vm.SelectedTemplate is not { } template || !_vm.CanEditTemplate) return;
        try
        {
            var detail = await _regularApi.GetTemplateByIdAsync(customer.Id, template.Id);
            var dialog = new OrderTemplateEditorWindow(_regularApi, _requestApi, _locationPicker, customer.Id, detail) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() == true)
            {
                await _vm.LoadCustomerDataAsync();
            }
            else if (dialog.OutcomeUnknown)
            {
                _vm.RegisterOutcomeUnknown("Chưa rõ kết quả cập nhật mẫu. Hãy bấm Làm mới để đối chiếu.");
            }
        }
        catch (Exception ex)
        {
            _vm.StatusMessage = ex.Message;
        }
    }

    private async void DeactivateTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedTemplate is null) return;
        if (MessageBox.Show(Window.GetWindow(this), "Ngừng sử dụng mẫu vận chuyển này?", "Xác nhận", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await _vm.DeactivateTemplateAsync();
    }

    private void CreateOrderFromTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedCustomer is not { } customer || _vm.SelectedTemplate is not { } template || !_vm.CanCreateOrderFromTemplate) return;
        var customerApi = App.Services.GetRequiredService<ICustomerApiClient>();
        var dialog = new CreateFromTemplateWindow(
            _regularApi,
            _requestApi,
            customerApi,
            customer.Id,
            template.Id,
            _vm.ActiveAgreement is not null,
            CreateFromTemplateWindow.FormatCustomer(customer))
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() == true && dialog.CreatedRequest is not null)
        {
            _vm.StatusMessage = $"Đã tạo đơn nháp {dialog.CreatedRequest.Request.RequestCode} từ mẫu {template.TemplateCode}.";
        }
        else if (dialog.OutcomeUnknown)
        {
            _vm.RegisterOutcomeUnknown("Chưa rõ kết quả tạo đơn từ mẫu. Hãy kiểm tra danh sách Yêu cầu vận chuyển trước khi gửi lại.");
        }
    }

    private string? PromptReason(string title, string prompt)
    {
        var box = new TextBox { Margin = new Thickness(0, 8, 0, 12), Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
        var win = new Window
        {
            Title = title,
            Width = 420,
            Height = 190,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this)
        };
        var ok = new Button { Content = "Xác nhận", Width = 96, Height = 34, IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = "Hủy", Width = 80, Height = 34, IsCancel = true };
        ok.Click += (_, _) => win.DialogResult = true;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        win.Content = panel;
        return win.ShowDialog() == true ? box.Text.Trim() : null;
    }
}
