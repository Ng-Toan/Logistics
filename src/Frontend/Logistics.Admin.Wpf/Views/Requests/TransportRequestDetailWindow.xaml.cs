using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Admin.Wpf.Services;

namespace Logistics.Admin.Wpf.Views.Requests;

public partial class TransportRequestDetailWindow : Window
{
    private readonly long _requestId;
    private readonly TransportRequestDetailViewModel _viewModel;

    private CancellationTokenSource? _loadCancellation;
    private bool _started;

    public TransportRequestDetailWindow(long requestId) : this(requestId,App.Services.GetRequiredService<TransportRequestDetailViewModel>()) { }

    public TransportRequestDetailWindow(long requestId,TransportRequestDetailViewModel viewModel)
    {
        InitializeComponent();

        _requestId = requestId;

        _viewModel = viewModel;

        DataContext = _viewModel;
    }

    private async void Window_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _viewModel.AttachReview();

        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;

        try
        {
            await _viewModel.LoadAsync(
                _requestId,
                cancellation.Token);
        }
        finally
        {
            _loadCancellation = null;
            cancellation.Dispose();
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _loadCancellation?.Cancel();
        _viewModel.DetachReview();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
    private async void Approve_Click(object sender,RoutedEventArgs e)=>await _viewModel.ReviewAsync(RequestReviewAction.Approve,this);
    private async void Reject_Click(object sender,RoutedEventArgs e)=>await _viewModel.ReviewAsync(RequestReviewAction.Reject,this);
}

public sealed class RequestDetailTimeConverter : IValueConverter
{
    public object Convert(
        object value,
        Type targetType,
        object parameter,
        CultureInfo culture)
    {
        return value is DateTimeOffset time
            ? time.ToOffset(TimeSpan.FromHours(7))
                .ToString("dd/MM/yyyy HH:mm", culture)
            : "Chưa khai báo";
    }

    public object ConvertBack(
        object value,
        Type targetType,
        object parameter,
        CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public sealed class RequestStopReferenceConverter : IMultiValueConverter
{
    public object Convert(
        object[] values,
        Type targetType,
        object parameter,
        CultureInfo culture)
    {
        if (values.Length < 2
            || values[0] is not long id
            || values[1] is not IEnumerable<RequestStopResponse> stops)
        {
            return "Chưa tải điểm";
        }

        var stop = stops.FirstOrDefault(item => item.Id == id);

        return stop is null
            ? "Không tìm thấy điểm"
            : $"{stop.SequenceNumber} — {stop.ContactName}";
    }

    public object[] ConvertBack(
        object value,
        Type[] targetTypes,
        object parameter,
        CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
