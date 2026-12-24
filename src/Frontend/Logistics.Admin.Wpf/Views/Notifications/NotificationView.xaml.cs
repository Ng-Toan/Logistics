using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Views.Notifications;

public partial class NotificationView : UserControl
{
    private readonly NotificationViewModel _viewModel;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private CancellationTokenSource? _lifetime;
    public event Action<long>? OpenTrip;
    public NotificationView() : this(null) { }
    public NotificationView(INotificationApiClient? api)
    {
        InitializeComponent();
        DataContext = _viewModel = new NotificationViewModel(api);
        Loaded += async (_, _) =>
        {
            if (_lifetime != null) return;
            _lifetime = new CancellationTokenSource();
            _timer.Start(); await WithLifetime(_viewModel.RefreshAsync);
        };
        _timer.Tick += async (_, _) => await WithLifetime(_viewModel.RefreshAsync);
        Unloaded += (_, _) =>
        {
            _timer.Stop(); var lifetime = _lifetime; _lifetime = null;
            lifetime?.Cancel(); _viewModel.Deactivate(); lifetime?.Dispose();
        };
    }
    private async Task WithLifetime(Func<CancellationToken, Task> action) {
        if(_lifetime is not {} lifetime)return;
        var token=lifetime.Token;
        await action(token);
        if(token.IsCancellationRequested)return;
        await SettingsRefreshInterval.ApplyAsync(_timer,token);
    }
    private async void ApplyFilters_Click(object sender, RoutedEventArgs e) => await WithLifetime(_viewModel.ApplyFiltersAsync);
    private async void Reload_Click(object sender, RoutedEventArgs e) => await WithLifetime(_viewModel.RefreshCurrentAsync);
    private async void KindFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_lifetime == null || !ReferenceEquals(e.OriginalSource, KindFilter)) return;
        if (KindFilter.SelectedValue is not string kind) return;
        _viewModel.SelectedKind = kind;
        await WithLifetime(_viewModel.ApplyFiltersAsync);
    }
    private async void Previous_Click(object sender, RoutedEventArgs e) => await WithLifetime(_viewModel.PreviousAsync);
    private async void Next_Click(object sender, RoutedEventArgs e) => await WithLifetime(_viewModel.NextAsync);
    private async void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true; await WithLifetime(_viewModel.ApplyFiltersAsync);
    }
    private void OpenTrip_Click(object sender, RoutedEventArgs e)
    { if (sender is Button { Tag: long id }) OpenTrip?.Invoke(id); }
}
