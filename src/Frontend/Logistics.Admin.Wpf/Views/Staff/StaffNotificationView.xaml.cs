using System.Windows;
using System.Windows.Controls;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Views.Staff;

public partial class StaffNotificationView : UserControl
{
    private bool _busy;
    private int _unreadCount;

    public event Action<StaffNotificationReadRequest>? MarkRead;
    public event Action? Reload;

    public StaffNotificationView()
    {
        InitializeComponent();
        UpdateActionState();
    }

    public void Show(StaffNotificationResponse data)
    {
        var key = (Items.SelectedItem as StaffWorkspaceItem)?.Key;
        _unreadCount = data.UnreadCount;
        Items.ItemsSource = data.Items;
        Items.SelectedItem = data.Items.FirstOrDefault(x => x.Key == key);
        Feedback.Text = data.Items.Count == 0 ? "Bạn chưa có thông báo." : $"{data.UnreadCount} thông báo chưa đọc";
        UnreadPillText.Text = $"{data.UnreadCount} chưa đọc";
        UnreadPill.Visibility = data.UnreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateActionState();
    }

    public void SetBusy(bool busy)
    {
        _busy = busy;
        if (ReloadButton is not null) ReloadButton.IsEnabled = !busy;
        UpdateActionState();
    }

    public void ShowError() => Feedback.Text = "Chưa tải được thông báo. Bấm Tải lại để thử lại.";

    private void UpdateActionState()
    {
        if (ReadButton is null || ReadAllButton is null || Items is null) return;
        ReadButton.IsEnabled = !_busy && Items.SelectedItem is StaffWorkspaceItem { IsRead: false };
        ReadAllButton.IsEnabled = !_busy && _unreadCount > 0;
    }

    private void Items_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActionState();
    private void Reload_Click(object sender, RoutedEventArgs e) => Reload?.Invoke();
    private void Read_Click(object sender, RoutedEventArgs e) { if (Items.SelectedItem is StaffWorkspaceItem item) MarkRead?.Invoke(new(item.Key)); }
    private void All_Click(object sender, RoutedEventArgs e) => MarkRead?.Invoke(new(All: true));
}
