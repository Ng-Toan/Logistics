using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Views.Staff;

public partial class StaffDashboardView : UserControl
{
    private readonly StaffWorkspaceApiClient api;
    private CancellationTokenSource? lifetime;
    private bool busy;
    private long generation;
    public event Action<StaffWorkspaceItem>? OpenItem;
    public event Action<string>? Create;

    public StaffDashboardView(StaffWorkspaceApiClient api)
    {
        InitializeComponent();
        this.api = api;
        Loaded += async (_, _) => { EndLoad(); lifetime = new(); await LoadAsync(); };
        Unloaded += (_, _) => EndLoad();
    }

    private void EndLoad()
    {
        generation++;
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
        busy = false;
        UpdateOpenButton();
    }

    private void UpdateOpenButton()
    {
        if (OpenItemButton is not null && Actions is not null)
            OpenItemButton.IsEnabled = !busy && Actions.SelectedItem is StaffWorkspaceItem;
    }

    private async Task LoadAsync()
    {
        if (busy || lifetime is null) return;
        var token = lifetime.Token;
        var currentGeneration = generation;
        busy = true;
        UpdateOpenButton();
        Feedback.Text = "Đang tải công việc…";
        try
        {
            var data = await api.DashboardAsync(token);
            if (token.IsCancellationRequested) return;
            ReturnedCount.Text = data.Returned.ToString();
            PendingCount.Text = data.PendingReview.ToString();
            DraftCount.Text = data.Drafts.ToString();
            TransitCount.Text = data.InTransit.ToString();
            Actions.ItemsSource = data.ActionItems;
            Recent.ItemsSource = data.Recent;
            EmptyActions.Visibility = data.ActionItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Actions.Visibility = data.ActionItems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (EmptyRecent is not null)
                EmptyRecent.Visibility = data.Recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Feedback.Text = data.Recent.Count == 0 ? "Chưa có cập nhật trên các hồ sơ của bạn." : string.Empty;
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
                Feedback.Text = "Không tải được công việc. Bấm Tải lại để thử lại.";
        }
        finally
        {
            if (generation == currentGeneration)
            {
                busy = false;
                UpdateOpenButton();
            }
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private void Actions_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateOpenButton();
    private void Open_Click(object sender, RoutedEventArgs e) { if (!busy && Actions.SelectedItem is StaffWorkspaceItem item) OpenItem?.Invoke(item); }
    private void Open_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; Open_Click(sender, e); } }
    private void Customer_Click(object sender, RoutedEventArgs e) => Create?.Invoke("customer");
    private void Request_Click(object sender, RoutedEventArgs e) => Create?.Invoke("request");
    private void Quote_Click(object sender, RoutedEventArgs e) => Create?.Invoke("quote");
}
