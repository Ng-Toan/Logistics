using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

// Owned by a single list view. A canceled/obsolete response can never open an editor.
public sealed class RequestExcelImportSession(ITransportRequestApiClient api) : BaseViewModel
{
    private CancellationTokenSource? _cancellation;
    private long _revision;
    private bool _isBusy;
    private string _statusMessage = "";
    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public event Action<string>? AlertRequested;

    public async Task RunAsync(Func<string?> chooseFile, Func<TransportRequestImportResult, Task> openEditor)
    {
        if (IsBusy) return;
        var revision = ++_revision;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        IsBusy = true;
        try
        {
            var path = chooseFile();
            if (path is null) { StatusMessage = ""; return; }
            if (revision != _revision) return;
            StatusMessage = "Đang đọc Excel… Bạn có thể hủy.";
            var result = await api.ImportExcelAsync(path, cancellation.Token);
            if (cancellation.IsCancellationRequested || revision != _revision) return;
            if (!result.CanPopulateForm || result.Source != "Excel")
                throw new AuthenticationApiException("File không thể dùng để điền yêu cầu. Kiểm tra mẫu Excel và thử lại.");
            StatusMessage = "Đã đọc Excel. Dữ liệu chưa được lưu.";
            await openEditor(result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (AuthenticationApiException error)
        { if (revision == _revision) { StatusMessage = error.Message; AlertRequested?.Invoke(error.Message); } }
        catch (Exception)
        {
            if (revision == _revision)
            { StatusMessage = "Không đọc được Excel. Kiểm tra file và thử lại."; AlertRequested?.Invoke(StatusMessage); }
        }
        finally
        {
            if (revision == _revision) { _cancellation = null; IsBusy = false; }
        }
    }

    public void Cancel()
    {
        ++_revision;
        var cancellation = _cancellation;
        _cancellation = null;
        StatusMessage = IsBusy ? "Đã hủy nhập Excel." : StatusMessage;
        IsBusy = false;
        cancellation?.Cancel();
    }
}
