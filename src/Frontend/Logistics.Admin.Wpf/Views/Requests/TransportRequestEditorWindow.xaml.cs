using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.Services;

namespace Logistics.Admin.Wpf.Views.Requests;

public partial class TransportRequestEditorWindow : Window
{
    private readonly long? _requestId;
    private readonly TransportRequestEditorViewModel _viewModel;

    private CancellationTokenSource? _loadCancellation;
    private bool _started;
    private bool _initialLoadFinished;
    private bool _pickingLocation;
    private CancellationTokenSource? _mapCancellation;
    private bool _savedSuccessfully;
    private readonly Func<bool>? _confirmDiscard;
    private readonly TransportRequestImportResult? _import;
    private CreateTransportRequestDraftRequest? _proposalInput;
    public CreateTransportRequestDraftRequest? EditedProposal { get; private set; }

    public TransportRequestEditorWindow(CreateTransportRequestDraftRequest proposal) : this()
    {
        _proposalInput = proposal;
        Title = "Xem và sửa đề xuất AI · chưa tạo yêu cầu";
        SaveDraftButton.Content = "Cập nhật đề xuất";
        SubmitRequestButton.Visibility = Visibility.Collapsed;
    }

    public TransportRequestEditorWindow(long? requestId = null, TransportRequestImportResult? import = null)
        : this(App.Services.GetRequiredService<TransportRequestEditorViewModel>(),requestId, import: import) { }

    public TransportRequestEditorWindow(TransportRequestEditorViewModel viewModel,long? requestId = null,Func<bool>? confirmDiscard = null, TransportRequestImportResult? import = null)
    {
        InitializeComponent();

        _requestId = requestId;

        _viewModel = viewModel;
        _confirmDiscard = confirmDiscard;
        _import = import;

        DataContext = _viewModel;
        _viewModel.Saved += ViewModel_Saved;
        _viewModel.WarningRequested += ViewModel_WarningRequested;
        _viewModel.PropertyChanged += ViewModel_LayoutChanged;
    }

    public TransportRequestDetailResponse? SavedResult =>
        _viewModel.SavedResult;
    public TransportRequestDetailResponse? LastPersistedResult =>
        _viewModel.LastPersistedResult;

    private async void Window_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (_started)
        {
            return;
        }

        _started = true;

        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;

        try
        {
            if (_proposalInput is not null) await _viewModel.InitializeProposalAsync(_proposalInput, cancellation.Token);
            else if (_import is null) await _viewModel.InitializeAsync(_requestId, cancellation.Token);
            else if (!await _viewModel.InitializeFromExcelAsync(_import, cancellation.Token) && !cancellation.IsCancellationRequested)
            {
                MessageBox.Show(this, _viewModel.StatusMessage, "Không mở được dữ liệu Excel", MessageBoxButton.OK, MessageBoxImage.Warning);
                Close();
            }
        }
        finally
        {
            _initialLoadFinished = true;
            _loadCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ViewModel_Saved(object? sender, EventArgs e)
    {
        _savedSuccessfully = true;
        DialogResult = true;
    }

    private void Window_Closing(
        object? sender,
        CancelEventArgs e)
    {
        // Không đóng form trong lúc đang gửi thao tác lưu.
        if (_pickingLocation) _mapCancellation?.Cancel();
        if (_pickingLocation || (_initialLoadFinished && _viewModel.IsBusy))
        {
            e.Cancel = true;
            return;
        }
        CommitPendingEdits();
        if (!_savedSuccessfully && _viewModel.HasUnsavedChanges
            && !(_confirmDiscard?.Invoke() ?? MessageBox.Show(this,"Thay đổi trong form chưa được lưu. Bạn có muốn bỏ các thay đổi và đóng?",
                "Dữ liệu chưa lưu",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No) == MessageBoxResult.Yes))
            e.Cancel = true;
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _loadCancellation?.Cancel();
        _mapCancellation?.Cancel();
        _viewModel.Saved -= ViewModel_Saved;
        _viewModel.WarningRequested -= ViewModel_WarningRequested;
        _viewModel.PropertyChanged -= ViewModel_LayoutChanged;
    }
    private void ViewModel_WarningRequested(string message)
    {
        MessageBox.Show(
            this,
            message,
            "Kiểm tra dữ liệu yêu cầu",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ViewModel_LayoutChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(_viewModel.SelectedStop) or nameof(_viewModel.SelectedLot) or nameof(_viewModel.SelectedTabIndex))
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                GeneralScroll.ScrollToTop(); StopDetailScroll.ScrollToTop(); CargoDetailScroll.ScrollToTop();
            }));
    }
    private void FocusAddedField(string name) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
    {
        if (FindName(name) is FrameworkElement input) { input.BringIntoView(); input.Focus(); }
    }));
    private void AddStop_Click(object sender, RoutedEventArgs e) => FocusAddedField("StopContact");
    private void AddCargo_Click(object sender, RoutedEventArgs e) => FocusAddedField("CargoNameInput");
    private void ClearStopSelection_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedStop = null;
    private void ClearCargoSelection_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedLot = null;

    private async void PickSavedAddress_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanEdit || _viewModel.SelectedStop is not { } stop || _viewModel.SelectedCustomerId is not { } customerId)
        {
            MessageBox.Show(this, "Vui lòng chọn khách hàng và điểm dừng trước khi chọn từ sổ địa chỉ.", "Sổ địa chỉ");
            return;
        }

        var regularApi = App.Services.GetService<IRegularCustomerApiClient>();
        if (regularApi is null) return;
        var snapshot = stop.CaptureLocationRequest();
        try
        {
            var addresses = await regularApi.GetSavedAddressesAsync(customerId, includeInactive: false);
            if (!_viewModel.CanEdit
                || _viewModel.SelectedCustomerId != customerId
                || !ReferenceEquals(_viewModel.SelectedStop, stop)
                || stop.CaptureLocationRequest() != snapshot)
            {
                MessageBox.Show(this, "Khách hàng hoặc điểm dừng đã thay đổi trong lúc tải sổ địa chỉ.", "Sổ địa chỉ");
                return;
            }
            if (addresses.Count == 0)
            {
                MessageBox.Show(this, "Khách hàng chưa có địa chỉ đã lưu đang hoạt động.", "Sổ địa chỉ");
                return;
            }

            var combo = new ComboBox
            {
                ItemsSource = addresses,
                DisplayMemberPath = "Label",
                SelectedIndex = 0,
                Height = 34,
                Margin = new Thickness(0, 8, 0, 12)
            };
            var ok = new Button { Content = "Áp dụng", Width = 92, Height = 34, IsDefault = true };
            var dlg = new Window
            {
                Title = "Chọn từ sổ địa chỉ đã xác nhận",
                Width = 400,
                Height = 180,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this
            };
            ok.Click += (_, _) => dlg.DialogResult = true;
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = "Chọn địa chỉ khách quen đã xác nhận bản đồ:" });
            panel.Children.Add(combo);
            panel.Children.Add(ok);
            dlg.Content = panel;
            if (dlg.ShowDialog() != true || combo.SelectedItem is not Logistics.Contracts.RegularCustomers.SavedAddressResponse addr)
                return;

            var confirmation = await regularApi.IssueSavedAddressLocationConfirmationAsync(customerId, addr.Id, stop.ClientKey);
            if (!_viewModel.CanEdit
                || _viewModel.SelectedCustomerId != customerId
                || !ReferenceEquals(_viewModel.SelectedStop, stop)
                || stop.CaptureLocationRequest() != snapshot)
            {
                MessageBox.Show(this, "Khách hàng hoặc điểm dừng đã thay đổi; đã hủy áp dụng địa chỉ cũ.", "Sổ địa chỉ");
                return;
            }
            stop.Address = addr.Address;
            stop.LatitudeText = addr.Latitude.ToString(System.Globalization.CultureInfo.InvariantCulture);
            stop.LongitudeText = addr.Longitude.ToString(System.Globalization.CultureInfo.InvariantCulture);
            stop.ContactName = addr.ContactName;
            stop.ContactPhone = addr.ContactPhone;
            stop.HandlingProvider = addr.DefaultHandlingProvider;
            stop.SetLocationReceipt(confirmation.Token);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Không áp dụng được sổ địa chỉ", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void PickLocation_Click(object sender, RoutedEventArgs e)
    {
        if (_pickingLocation || !_viewModel.CanEdit) return;
        if (!CommitPendingEdits()) return;
        var picker = App.Services.GetRequiredService<IRequestStopLocationPicker>();
        var client = App.Services.GetRequiredService<ITransportRequestApiClient>();
        var flow = new RequestLocationSelectionFlow(() => _viewModel.Stops, () => _viewModel.CargoLots,
            _viewModel.SelectedStop?.ClientKey, () => new { _viewModel.SelectedCustomerId,
                _viewModel.RequestedPickupText, _viewModel.RequestedDeliveryText, _viewModel.CanEdit });
        using var cancellation = new CancellationTokenSource(); _mapCancellation = cancellation; _pickingLocation = true;
        var content = Content as UIElement; var enabled = content?.IsEnabled ?? true;
        if (content is not null) content.IsEnabled = false;
        LocationSelectionOutcome? outcome = null;
        try
        {
            await picker.PickAsync(flow.Request, this, async (selection, token) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation.Token);
                linked.Token.ThrowIfCancellationRequested();
                outcome = await flow.ConfirmAndApplyAsync(selection, client.ConfirmLocationAsync, linked.Token); return outcome;
            }, cancellation.Token);
            if (outcome?.Status == LocationSelectionStatus.Applied && outcome.IsInServiceArea == false)
                MessageBox.Show(this, "Đã xác nhận vị trí. Yêu cầu có điểm ngoài vùng phục vụ và được ghi nhận kèm cảnh báo.", "Cảnh báo vùng phục vụ", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { MessageBox.Show(this, "Không mở được bản đồ. Dữ liệu form được giữ nguyên; hãy thử lại.", "Bản đồ", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally
        {
            cancellation.Cancel();
            _mapCancellation = null; _pickingLocation = false; if (content is not null) content.IsEnabled = enabled;
        }
    }
    private static IEnumerable<System.Windows.Controls.DataGrid> FindGrids(DependencyObject parent)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is System.Windows.Controls.DataGrid grid) yield return grid;
            foreach (var descendant in FindGrids(child)) yield return descendant;
        }
    }
    private bool CommitPendingEdits()
    {
        foreach(var text in FindElements<System.Windows.Controls.TextBox>(this))
            text.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        foreach(var grid in FindGrids(this))
            if(!grid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Cell,true) || !grid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row,true))
            { MessageBox.Show(this,"Vui lòng sửa ô dữ liệu đang nhập trước khi tiếp tục.","Dữ liệu đang sửa"); return false; }
        return true;
    }
    private void Save_Click(object sender,RoutedEventArgs e)
    {
        if (!CommitPendingEdits()) return;
        if (_proposalInput is null) { _viewModel.SaveCommand.Execute(null); return; }
        EditedProposal = _viewModel.CaptureProposal();
        if (EditedProposal is null) return;
        _savedSuccessfully = true;
        DialogResult = true;
    }
    private void Submit_Click(object sender,RoutedEventArgs e) { if(CommitPendingEdits()) _viewModel.SubmitCommand.Execute(null); }
    private void Field_LostFocus(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement { DataContext: RequestEditorRow row, Tag: string field }) _viewModel.ValidateField(row,field);
    }
    private void ValidationIssue_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not FrameworkElement { DataContext: RequestValidationIssue issue }) return;
        FocusValidationIssue(issue);
    }
    private void ValidationGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RequestValidationGroup group }) FocusValidationIssue(group.FirstIssue);
    }
    private void SummaryTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.CommandParameter?.ToString(), out var tab))
            _viewModel.SelectedTabIndex = tab;
    }
    private void FocusValidationIssue(RequestValidationIssue issue)
    {
        _viewModel.NavigateIssue(issue);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,new Action(() =>
        {
            if(issue.Row is TransportRequestStopEditorItem stop) StopSummaryList.ScrollIntoView(stop);
            if(issue.Row is TransportRequestCargoEditorItem lot) CargoSummaryList.ScrollIntoView(lot);
            var target = issue.Field is "LatitudeText" or "LongitudeText" ? OpenRequestMapButton : FindElements<FrameworkElement>(this).FirstOrDefault(v=>Equals(v.Tag,issue.Field)
                && (issue.Row is null || ReferenceEquals(v.DataContext,issue.Row)));
            target?.BringIntoView(); target?.Focus();
        }));
    }
    private static IEnumerable<T> FindElements<T>(DependencyObject parent) where T:DependencyObject
    {
        for(var i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=System.Windows.Media.VisualTreeHelper.GetChild(parent,i);
            if(child is T match) yield return match;
            foreach(var nested in FindElements<T>(child)) yield return nested;
        }
    }

    private async void SearchCustomers_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TransportRequestEditorViewModel model) await model.SearchCustomersAsync();
    }
}
