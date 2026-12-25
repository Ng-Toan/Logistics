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
    private bool _inboxInitialized;

    public event Action<long>? OpenTrip;
    public event Action? OpenRequests;
    public event Action? OpenQuotes;
    public event Action? OpenContracts;
    public event Action? OpenSchedules;

    public NotificationView() : this(null, null, null)
    {
    }

    public NotificationView(
        INotificationApiClient? api,
        INotificationInboxApiClient? inboxApi = null,
        AdminNotificationBadgeCoordinator? badge = null)
    {
        InitializeComponent();
        DataContext = _viewModel = new NotificationViewModel(api, inboxApi, badge);

        Loaded += async (_, _) =>
        {
            if (_lifetime != null)
            {
                return;
            }

            _lifetime = new CancellationTokenSource();
            _timer.Start();
            await WithLifetime(_viewModel.RefreshAsync);
        };

        _timer.Tick += async (_, _) => await WithLifetime(_viewModel.RefreshAsync);

        Unloaded += (_, _) =>
        {
            _timer.Stop();
            var lifetime = _lifetime;
            _lifetime = null;
            lifetime?.Cancel();
            _viewModel.Deactivate();
            lifetime?.Dispose();
        };
    }

    private async Task WithLifetime(Func<CancellationToken, Task> action)
    {
        if (_lifetime is not { } lifetime)
        {
            return;
        }

        var token = lifetime.Token;
        await action(token);
        if (token.IsCancellationRequested)
        {
            return;
        }

        await SettingsRefreshInterval.ApplyAsync(_timer, token);
    }

    private async void NotificationTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, NotificationTabControl))
        {
            return;
        }

        if (_lifetime is null || !ReferenceEquals(NotificationTabControl.SelectedItem, SystemInboxTab))
        {
            return;
        }

        if (!_inboxInitialized && _viewModel.HasInboxClient)
        {
            _inboxInitialized = true;
            await WithLifetime(_viewModel.RefreshInboxAsync);
        }
    }

    private async void ApplyFilters_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.ApplyFiltersAsync);

    private async void Reload_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.RefreshCurrentAsync);

    private async void KindFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_lifetime == null || !ReferenceEquals(e.OriginalSource, KindFilter))
        {
            return;
        }

        if (KindFilter.SelectedValue is not string kind)
        {
            return;
        }

        _viewModel.SelectedKind = kind;
        await WithLifetime(_viewModel.ApplyFiltersAsync);
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.PreviousAsync);

    private async void Next_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.NextAsync);

    private async void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await WithLifetime(_viewModel.ApplyFiltersAsync);
    }

    private void OpenTrip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long id })
        {
            OpenTrip?.Invoke(id);
        }
    }

    private async void ApplyInboxFilters_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.ApplyInboxFiltersAsync);

    private async void ReloadInbox_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.RefreshInboxAsync);

    private async void InboxTypeFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_lifetime == null || !_inboxInitialized || !ReferenceEquals(e.OriginalSource, InboxTypeFilter))
        {
            return;
        }

        if (InboxTypeFilter.SelectedValue is not string type)
        {
            return;
        }

        _viewModel.SelectedInboxType = type;
        await WithLifetime(_viewModel.ApplyInboxFiltersAsync);
    }

    private async void InboxUnreadOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (_lifetime == null || !_inboxInitialized)
        {
            return;
        }

        await WithLifetime(_viewModel.ApplyInboxFiltersAsync);
    }

    private async void InboxSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await WithLifetime(_viewModel.ApplyInboxFiltersAsync);
    }

    private async void MarkAllRead_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.MarkAllInboxReadAsync);

    private async void InboxMarkRead_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NotificationInboxRow row })
        {
            await WithLifetime(ct => _viewModel.MarkInboxReadAsync(row.Source.Id, ct));
        }
    }

    private void InboxNavigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: NotificationInboxRow row } || !row.CanNavigate)
        {
            return;
        }

        switch ((row.Source.RelatedEntityType?.ToUpperInvariant(), row.Source.RelatedEntityId))
        {
            case ("TRIP", long tripId) when tripId > 0:
                OpenTrip?.Invoke(tripId);
                break;
            case ("TRANSPORT_REQUEST", > 0):
                OpenRequests?.Invoke();
                break;
            case ("QUOTATION", > 0):
                OpenQuotes?.Invoke();
                break;
            case ("CONTRACT", > 0):
                OpenContracts?.Invoke();
                break;
            case ("WORK_SCHEDULE", > 0):
                OpenSchedules?.Invoke();
                break;
        }
    }

    private async void InboxPrevious_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.PreviousInboxAsync);

    private async void InboxNext_Click(object sender, RoutedEventArgs e) =>
        await WithLifetime(_viewModel.NextInboxAsync);
}
