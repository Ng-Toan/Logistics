using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;
using Microsoft.Win32;

namespace Logistics.Admin.Wpf.Views.Requests;

public partial class RequestView : UserControl
{
    private readonly TransportRequestListViewModel _viewModel;
    private CancellationTokenSource? _loadCancellation;
    private bool _editorOpen;

    public RequestView() : this(App.Services.GetRequiredService<TransportRequestListViewModel>())
    {
    }

    public RequestView(TransportRequestListViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        StaffRejectionColumn.Visibility = viewModel.IsStaff ? Visibility.Visible : Visibility.Collapsed;

        DataContext = _viewModel;
        _viewModel.ExcelImport.AlertRequested += message => MessageBox.Show(Window.GetWindow(this), message, "Nhập Excel", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void RequestView_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        _viewModel.AttachReview();
        if (_loadCancellation is not null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;

        try
        {
            await _viewModel.LoadAsync(cancellation.Token);
        }
        finally
        {
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                _loadCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void RequestView_Unloaded(
        object sender,
        RoutedEventArgs e)
    {
        _loadCancellation?.Cancel();
        _viewModel.ExcelImport.Cancel();
        _viewModel.DetachReview();
    }

    private void RequestSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        RequestSearchBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if (_viewModel.SearchCommand.CanExecute(null)) _viewModel.SearchCommand.Execute(null);
        e.Handled = true;
    }

    private void ViewDetail_Click(
        object sender,
        RoutedEventArgs e)
    {
        var selected = _viewModel.SelectedRequest;

        if (selected is null || _viewModel.IsBusy || _viewModel.ExcelImport.IsBusy || _editorOpen)
        {
            return;
        }

        var window = new TransportRequestDetailWindow(selected.Id)
        {
            Owner = Window.GetWindow(this)
        };

        window.ShowDialog();
    }

    private async void Approve_Click(object sender,RoutedEventArgs e)=>await _viewModel.ReviewAsync(RequestReviewAction.Approve,Window.GetWindow(this));
    private async void Reject_Click(object sender,RoutedEventArgs e)=>await _viewModel.ReviewAsync(RequestReviewAction.Reject,Window.GetWindow(this));
    private async void DeleteDraft_Click(object sender,RoutedEventArgs e)=>await _viewModel.ReviewAsync(RequestReviewAction.DeleteDraft,Window.GetWindow(this));

    private async void CreateDraft_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_viewModel.IsBusy || _viewModel.ExcelImport.IsBusy || _editorOpen)
        {
            return;
        }

        var window = new TransportRequestEditorWindow
        {
            Owner = Window.GetWindow(this)
        };

        _editorOpen = true;
        try { window.ShowDialog(); }
        finally { _editorOpen = false; }
        if (window.LastPersistedResult is not null)
        {
            await RefreshAfterEditorAsync(window);
        }
    }

    private void OpenCreateMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_editorOpen || _viewModel.IsBusy || _viewModel.ExcelImport.IsBusy) return;
        if (sender is Button { ContextMenu: { } menu } button)
        { menu.PlacementTarget = button; menu.IsOpen = true; }
    }

    private async void ImportExcel_Click(object sender, RoutedEventArgs e)
    {
        if (_editorOpen || _viewModel.IsBusy || !IsLoaded) return;
        await _viewModel.ExcelImport.RunAsync(() =>
        {
            var dialog = new OpenFileDialog { Title = "Chọn file yêu cầu Excel", Filter = "Excel (*.xlsx)|*.xlsx", Multiselect = false };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        }, async result =>
        {
            if (!IsLoaded || _editorOpen) return;
            var window = new TransportRequestEditorWindow(import: result) { Owner = Window.GetWindow(this) };
            _editorOpen = true;
            try { window.ShowDialog(); }
            finally { _editorOpen = false; }
            if (window.LastPersistedResult is not null && IsLoaded) await RefreshAfterEditorAsync(window);
        });
    }

    private void CancelExcel_Click(object sender, RoutedEventArgs e) => _viewModel.ExcelImport.Cancel();

    private void DownloadExcelTemplate_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Title = "Lưu mẫu Excel V1", FileName = "TransportRequest_Excel_V1.xlsx", Filter = "Excel (*.xlsx)|*.xlsx" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var source = System.IO.Path.Combine(AppContext.BaseDirectory, "Templates", "TransportRequest_Excel_V1.xlsx");
            if (!string.Equals(System.IO.Path.GetFullPath(source), System.IO.Path.GetFullPath(dialog.FileName), StringComparison.OrdinalIgnoreCase))
                System.IO.File.Copy(source, dialog.FileName, overwrite: true);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        { MessageBox.Show(Window.GetWindow(this), "Không lưu được mẫu Excel. Chọn vị trí khác và thử lại.", "Mẫu Excel", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void EditDraft_Click(
        object sender,
        RoutedEventArgs e)
    {
        var selected = _viewModel.SelectedRequest;

        if (selected is null
            || !selected.CanEditDraft
            || _viewModel.IsBusy || _viewModel.ExcelImport.IsBusy || _editorOpen)
        {
            return;
        }

        var window = new TransportRequestEditorWindow(selected.Id)
        {
            Owner = Window.GetWindow(this)
        };

        window.ShowDialog();
        if (window.LastPersistedResult is not null)
        {
            await RefreshAfterEditorAsync(window);
        }
    }

    private async Task RefreshAfterEditorAsync(
        TransportRequestEditorWindow window)
    {
        await _viewModel.LoadAsync();

        var savedId = window.LastPersistedResult?.Request.Id;

        if (savedId.HasValue)
        {
            var savedRow = _viewModel.RequestItems.FirstOrDefault(
                item => item.Id == savedId.Value);

            if (savedRow is not null)
            {
                _viewModel.SelectedRequest = savedRow;
            }
        }
    }
}
