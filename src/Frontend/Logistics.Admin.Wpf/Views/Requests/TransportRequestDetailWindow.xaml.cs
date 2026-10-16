using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Requests;

public partial class TransportRequestDetailWindow : Window
{
    private readonly long _requestId;
    private readonly TransportRequestDetailViewModel _viewModel;

    private CancellationTokenSource? _loadCancellation;
    private bool _started;

    public TransportRequestDetailWindow(long requestId)
    {
        InitializeComponent();

        _requestId = requestId;

        _viewModel = App.Services
            .GetRequiredService<TransportRequestDetailViewModel>();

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
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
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