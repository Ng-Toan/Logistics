using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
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
    private readonly TaskCompletionSource _initialLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly ConditionalWeakTable<Dispatcher, Dictionary<long, TransportRequestDetailWindow>> OpenWindows = new();
    private static Dictionary<long, TransportRequestDetailWindow> CurrentWindows => OpenWindows.GetValue(Dispatcher.CurrentDispatcher, _ => []);
    internal Task InitialLoad => _initialLoad.Task;

    public static TransportRequestDetailWindow OpenOrActivate(long requestId, Window? owner = null)
        => OpenOrActivate(requestId, owner, id => new TransportRequestDetailWindow(id));

    internal static TransportRequestDetailWindow OpenOrActivate(long requestId, Window? owner, Func<long, TransportRequestDetailWindow> create)
    {
        owner?.Dispatcher.VerifyAccess();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestId);
        if (CurrentWindows.TryGetValue(requestId, out var existing))
        {
            ActivateExisting(existing);
            return existing;
        }
        var window = create(requestId);
        // Reserve before Show/Loaded so repeated clicks also reuse a window whose read is pending.
        CurrentWindows.Add(requestId, window);
        try
        {
            if (owner is { IsLoaded: true }) window.Owner = owner;
            window.Show();
            return window;
        }
        catch
        {
            if (CurrentWindows.GetValueOrDefault(requestId) == window) CurrentWindows.Remove(requestId);
            window.Close();
            throw;
        }
    }

    private static void ActivateExisting(TransportRequestDetailWindow window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        // A review dialog may temporarily disable its owner; bring that dialog forward instead.
        var target = window.OwnedWindows.Cast<Window>().LastOrDefault(w => w.IsVisible && w.IsEnabled) ?? window;
        target.Activate();
    }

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

        // Include detail windows opened by older entry points (including ShowDialog).
        if (CurrentWindows.TryGetValue(_requestId, out var existing) && existing != this)
        {
            ActivateExisting(existing);
            Close();
            return;
        }
        CurrentWindows[_requestId] = this;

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
            _initialLoad.TrySetResult();
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        if (CurrentWindows.GetValueOrDefault(_requestId) == this) CurrentWindows.Remove(_requestId);
        _initialLoad.TrySetResult();
        _loadCancellation?.Cancel();
        _viewModel.DetachReview();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
    private Trips.TripDetailWindow? OwningTrip(long tripId)
    {
        Window? parent=this;
        // Only return through read-only request-detail windows. Never close an editor.
        while(parent is TransportRequestDetailWindow request)
        {
            if(!request.IsEnabled)return null;
            parent=request.Owner;
        }
        return parent is Trips.TripDetailWindow trip&&trip.TripId==tripId?trip:null;
    }
    internal bool CanReturnToTrip(long tripId)=>OwningTrip(tripId) is not null;
    internal bool TryReturnToTrip(long tripId)
    {
        if(OwningTrip(tripId) is not {} trip)return false;
        var path=new List<TransportRequestDetailWindow>();Window? current=this;
        while(current is TransportRequestDetailWindow request){path.Add(request);current=request.Owner;}
        foreach(var request in path)request.Close();
        if(trip.WindowState==WindowState.Minimized)trip.WindowState=WindowState.Normal;
        trip.Activate();return true;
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
