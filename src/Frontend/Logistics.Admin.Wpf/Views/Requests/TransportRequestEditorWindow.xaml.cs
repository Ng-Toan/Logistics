using System.ComponentModel;
using System.Windows;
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

    public TransportRequestEditorWindow(long? requestId = null)
    {
        InitializeComponent();

        _requestId = requestId;

        _viewModel = App.Services
            .GetRequiredService<TransportRequestEditorViewModel>();

        DataContext = _viewModel;
        _viewModel.Saved += ViewModel_Saved;
        _viewModel.WarningRequested += ViewModel_WarningRequested;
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
            await _viewModel.InitializeAsync(
                _requestId,
                cancellation.Token);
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
        // API đã trả kết quả lưu thành công.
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
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _loadCancellation?.Cancel();
        _mapCancellation?.Cancel();
        _viewModel.Saved -= ViewModel_Saved;
        _viewModel.WarningRequested -= ViewModel_WarningRequested;
    }
    private void ViewModel_WarningRequested(string message)
    {
        MessageBox.Show(
            this,
            message,
            "Không thể xóa điểm",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void PickLocation_Click(object sender, RoutedEventArgs e)
    {
        if (_pickingLocation || !_viewModel.CanEdit) return;
        var stop = _viewModel.SelectedStop;
        if (stop is null)
        {
            MessageBox.Show(this, "Chọn điểm lấy/giao cần xác định vị trí trước.", "Chọn vị trí");
            return;
        }

        var picker = App.Services.GetService<IRequestStopLocationPicker>();
        if (picker is null)
        {
            MessageBox.Show(this,
                "Thành phần chọn vị trí Map chưa được tích hợp. Chưa có vị trí nào được xác nhận.",
                "Chưa tích hợp Map", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _mapCancellation = cancellation;
        _pickingLocation = true;
        var content = Content as UIElement;
        var wasEnabled = content?.IsEnabled ?? true;
        if (content is not null) content.IsEnabled = false;
        try
        {
            var client = App.Services.GetRequiredService<ITransportRequestApiClient>();
            var outcome = await RequestLocationSelectionFlow.RunAsync(stop,
                () => _viewModel.Stops, () => _viewModel.CargoLots,
                (request, token) => picker.PickAsync(request, this, token),
                client.ConfirmLocationAsync, cancellation.Token);
            if (outcome.Status == LocationSelectionStatus.Stale)
                MessageBox.Show(this, "Dữ liệu đã thay đổi hoặc kết quả Map sai điểm/phiên. Hãy chọn lại.",
                    "Không cập nhật vị trí", MessageBoxButton.OK, MessageBoxImage.Warning);
            else if (outcome.Status == LocationSelectionStatus.Applied && outcome.IsInServiceArea == false)
                MessageBox.Show(this, "Server xác định vị trí nằm ngoài vùng phục vụ. Vui lòng kiểm tra trước khi gửi duyệt.",
                    "Cảnh báo vùng phục vụ", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) { }
        catch (AuthenticationApiException exception)
        {
            var title = exception.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => "Phiên đăng nhập hết hạn",
                System.Net.HttpStatusCode.Forbidden => "Không đủ quyền",
                System.Net.HttpStatusCode.ServiceUnavailable => "Chưa kiểm tra được vùng phục vụ",
                _ => "Lỗi API vị trí"
            };
            MessageBox.Show(this, exception.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (GeoApiException exception)
        {
            MessageBox.Show(this, exception.Message, "Lỗi dịch vụ Map", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            MessageBox.Show(this, "Không chọn được vị trí. Dữ liệu nhập được giữ nguyên; vui lòng thử lại.",
                "Lỗi Map", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _mapCancellation = null;
            _pickingLocation = false;
            if (content is not null) content.IsEnabled = wasEnabled;
        }
    }
}
