using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.IO;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Incidents;
using Logistics.Admin.Wpf.Views.Trips;

namespace Logistics.Admin.Wpf.Views.Incidents;

public partial class IncidentView : UserControl
{
    private readonly IIncidentApiClient incidents;
    private readonly ITripApiClient trips;
    private IReadOnlyList<IncidentRow> rows = [];
    private bool loaded;
    private bool busy;
    private bool outcomeUnknown;
    private readonly long? initialIncidentId;
    private readonly bool readOnly;

    internal IncidentView(IIncidentApiClient incidents, ITripApiClient trips,long? initialIncidentId=null, bool readOnly=false)
    {
        InitializeComponent();
        this.incidents = incidents;
        this.trips = trips;
        this.initialIncidentId=initialIncidentId;
        this.readOnly = readOnly;
        if (readOnly)
        {
            CreateButton.Visibility = AcceptButton.Visibility = UpdateButton.Visibility = ResolveButton.Visibility = Visibility.Collapsed;
            CreateButton.IsEnabled = AcceptButton.IsEnabled = UpdateButton.IsEnabled = ResolveButton.IsEnabled = false;
        }
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (busy) return;
        busy = true;
        UpdateActions();
        try
        {
            rows = (await incidents.ListAsync()).Select(item => new IncidentRow(item)).ToArray();
            loaded = true;
            outcomeUnknown = false;
            ApplyFilter();
            if(initialIncidentId is {} selected)IncidentGrid.SelectedItem=rows.FirstOrDefault(r=>r.Item.Id==selected);
        }
        catch (Exception error) { MessageBox.Show(error.Message, "Không thể tải sự cố", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { busy = false; UpdateActions(); }
    }

    private void ApplyFilter()
    {
        if (!loaded || IncidentGrid is null || SearchBox is null || StatusFilter is null || TypeFilter is null) return;
        var search = SearchBox.Text.Trim();
        var status = StatusFilter.SelectedValue as string;
        var type = TypeFilter.SelectedValue as string;
        var filtered = rows.Where(row =>
            (string.IsNullOrEmpty(search) || $"{row.TripCode} {row.DriverName} {row.Description}".Contains(search, StringComparison.CurrentCultureIgnoreCase))
            && (string.IsNullOrEmpty(status) || row.Item.Status == status)
            && (string.IsNullOrEmpty(type) || row.Item.Type == type)).ToArray();
        IncidentGrid.ItemsSource = filtered;
        ResultCount.Text = $"{filtered.Length} / {rows.Count} sự cố";
        EmptyState.Text = rows.Count == 0 ? "Chưa có sự cố." : "Không tìm thấy sự cố phù hợp.";
        EmptyState.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly || busy || outcomeUnknown) return;
        var dialog = new IncidentCreateWindow(incidents, trips) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await LoadAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            MarkOutcomeUnknown("Chưa rõ kết quả tạo sự cố. Hãy bấm Làm mới để đối chiếu danh sách.");
        }
    }

    private void UpdateActions()
    {
        var row = IncidentGrid.SelectedItem as IncidentRow;
        var canMutate = !readOnly && !busy && !outcomeUnknown;
        CreateButton.IsEnabled = canMutate;
        AcceptButton.IsEnabled = canMutate && row?.Item.Status == "Open";
        UpdateButton.IsEnabled = canMutate && row is not null && row.Item.Status != "Resolved";
        ResolveButton.IsEnabled = canMutate && row?.Item.Status == "InProgress";
        TripButton.IsEnabled = !busy && row is not null;
        RefreshButton.IsEnabled = !busy;
    }

    private void MarkOutcomeUnknown(string message)
    {
        outcomeUnknown = true;
        ResultCount.Text = message;
        UpdateActions();
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        var row = IncidentGrid.SelectedItem as IncidentRow;
        UpdateActions();
        DetailText.Text = row is null ? "Chọn một sự cố để xem chi tiết." :
            $"Người tạo: {row.Item.CreatedByRole ?? "Không rõ"} · Điểm liên quan: {row.Item.StopAddress ?? "Không có"}\n" +
            $"Khả năng tiếp tục: {ContinuationLabel(row.Item.Continuation)} · Người bị thương: {InjuryLabel(row.Item.Injuries)}\nMô tả: {row.Item.Description}\n" +
            (row.Item.Latitude is null ? "" : $"Vị trí khi báo: {row.Item.Latitude}, {row.Item.Longitude} · {row.Item.LocationRecordedAt?.ToLocalTime():dd/MM/yyyy HH:mm}\n") +
            string.Join("\n", row.Item.Updates.Select(update => $"{update.CreatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · {update.Description}")) +
            (row.Item.Resolution is null ? "" : $"\nKết quả: {row.Item.Resolution}");
        FilesPanel.Children.Clear();
        if (row is null) return;
        foreach (var file in row.Item.Attachments)
        {
            var button = new Button { Content = new TextBlock { Text = file.FileName }, Tag = global::Wpf.Ui.Controls.SymbolRegular.Eye24 };
            button.SetResourceReference(StyleProperty, "RequestListToolbarButton");
            button.Click += async (_, _) =>
            {
                try
                {
                    var bytes = await incidents.DownloadAsync(row.Item.Id, file.Id);
                    using var stream = new MemoryStream(bytes);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream; bitmap.EndInit();
                    var image = new Image { Source = bitmap, Stretch = System.Windows.Media.Stretch.Uniform };
                    new Window { Title = "Ảnh sự cố", Owner = Window.GetWindow(this), Width = 800, Height = 600, Content = image }.ShowDialog();
                }
                catch (Exception error) { MessageBox.Show(error.Message, "Không thể xem ảnh", MessageBoxButton.OK, MessageBoxImage.Warning); }
            };
            FilesPanel.Children.Add(button);
        }
    }

    private void OpenTrip_Click(object sender, RoutedEventArgs e)
    {
        if (IncidentGrid.SelectedItem is IncidentRow row)
            new TripDetailWindow(trips, row.Item.TripId, !readOnly) { Owner = Window.GetWindow(this) }.Show();
    }

    private static string ContinuationLabel(string? value) => value switch
    {
        "CAN_CONTINUE" => "Vẫn tiếp tục được", "CANNOT_CONTINUE" => "Hiện không thể tiếp tục", "UNKNOWN" => "Chưa xác định", _ => "Không có"
    };

    private static string InjuryLabel(string? value) => value switch
    {
        "YES" => "Có", "NO" => "Không", "UNKNOWN" => "Chưa xác định", _ => "Không có"
    };

    private async void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly || busy || outcomeUnknown || IncidentGrid.SelectedItem is not IncidentRow row) return;
        busy = true;
        UpdateActions();
        var accepted = false;
        try
        {
            await incidents.AcceptAsync(row.Item.Id, new(row.Item.RowVersion, null));
            accepted = true;
        }
        catch (AuthenticationApiException error)
        {
            if (error.OutcomeUnknown) MarkOutcomeUnknown(error.Message + " Hãy bấm Làm mới để đối chiếu danh sách.");
            MessageBox.Show(error.Message, "Không thể tiếp nhận", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            MarkOutcomeUnknown("Chưa xác định được kết quả tiếp nhận sự cố. Hãy bấm Làm mới để đối chiếu.");
            MessageBox.Show(error.Message, "Không thể tiếp nhận", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { busy = false; UpdateActions(); }
        if (accepted) await LoadAsync();
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly || busy || outcomeUnknown || IncidentGrid.SelectedItem is not IncidentRow row) return;
        var requestId = Guid.NewGuid();
        var dialog = new IncidentTextWindow("Bổ sung thông tin", "Nội dung bổ sung",
            value => incidents.UpdateAsync(row.Item.Id, new(row.Item.RowVersion, value, requestId))) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await LoadAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            MarkOutcomeUnknown("Chưa rõ kết quả bổ sung thông tin sự cố. Hãy bấm Làm mới để đối chiếu.");
        }
    }

    private async void Resolve_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly || busy || outcomeUnknown || IncidentGrid.SelectedItem is not IncidentRow row) return;
        var dialog = new IncidentTextWindow("Đóng sự cố", "Kết quả xử lý",
            value => incidents.ResolveAsync(row.Item.Id, new(row.Item.RowVersion, value))) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await LoadAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            MarkOutcomeUnknown("Chưa rõ kết quả đóng sự cố. Hãy bấm Làm mới để đối chiếu.");
        }
    }

    private sealed record IncidentRow(IncidentResponse Item)
    {
        public string TripCode => Item.TripCode;
        public string? DriverName => Item.DriverName;
        public string Description => Item.Description;
        public string ReportedLocal => Item.ReportedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
        public string StatusLabel => Item.Status switch { "Open" => "Mới báo", "InProgress" => "Đang xử lý", "Resolved" => "Đã xử lý", _ => Item.Status };
        public string TypeLabel => Item.Type switch
        {
            "TRAFFIC" => "Giao thông", "VEHICLE_BREAKDOWN" => "Sự cố phương tiện", "ACCIDENT" => "Tai nạn/va chạm",
            "STOP_ISSUE" => "Vướng mắc tại điểm", "DELIVERY_FAILED" => "Giao thất bại (cũ)", "OTHER" => "Khác", _ => Item.Type
        };
    }
}
