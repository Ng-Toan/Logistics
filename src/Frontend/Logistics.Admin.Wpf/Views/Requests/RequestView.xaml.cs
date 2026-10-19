using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Admin.Wpf.Services;

namespace Logistics.Admin.Wpf.Views.Requests;

public partial class RequestView : UserControl
{
    private readonly TransportRequestListViewModel _viewModel;
    private CancellationTokenSource? _loadCancellation;

    public RequestView() : this(App.Services.GetRequiredService<TransportRequestListViewModel>())
    {
    }

    public RequestView(TransportRequestListViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;

        DataContext = _viewModel;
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
        _viewModel.DetachReview();
    }

    private void ViewDetail_Click(
        object sender,
        RoutedEventArgs e)
    {
        var selected = _viewModel.SelectedRequest;

        if (selected is null || _viewModel.IsBusy)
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
        if (_viewModel.IsBusy)
        {
            return;
        }

        var window = new TransportRequestEditorWindow
        {
            Owner = Window.GetWindow(this)
        };

        window.ShowDialog();
        if (window.LastPersistedResult is not null)
        {
            await RefreshAfterEditorAsync(window);
        }
    }

    private async void EditDraft_Click(
        object sender,
        RoutedEventArgs e)
    {
        var selected = _viewModel.SelectedRequest;

        if (selected is null
            || !selected.CanEditDraft
            || _viewModel.IsBusy)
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
