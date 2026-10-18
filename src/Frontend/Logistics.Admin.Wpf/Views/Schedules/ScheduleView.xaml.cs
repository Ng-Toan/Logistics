using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Contracts.Schedules;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Schedules;

public partial class ScheduleView : UserControl
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly string[] DayNames = ["Thứ Hai", "Thứ Ba", "Thứ Tư", "Thứ Năm", "Thứ Sáu", "Thứ Bảy", "Chủ nhật"];
    private static readonly (string Code, string Label, string Time)[] Shifts =
    [
        ("MORNING", "Ca sáng", "06:00–14:00"),
        ("AFTERNOON", "Ca chiều", "14:00–22:00"),
        ("NIGHT", "Ca tối", "22:00–06:00")
    ];

    private readonly IWorkScheduleApiClient _client;
    private readonly IDriverApiClient _drivers;
    private DateOnly _weekStart;
    private WorkScheduleWeekResponse? _week;
    private bool _loaded;
    private int _loadVersion;
    private bool _busy;
    private bool _loadSucceeded;
    private bool _updatingDriverFilter;

    private sealed record DriverFilterOption(long? DriverId, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record EntryRow(WorkScheduleEntryResponse Entry)
    {
        public string TimeLabel => $"{Entry.StartAt.ToOffset(TimeSpan.FromHours(7)):dd/MM HH:mm} – {Entry.EndAt.ToOffset(TimeSpan.FromHours(7)):dd/MM HH:mm}";
        public string DriverLabel => $"{Entry.DriverName} · {Entry.DriverCode}";
        public string TypeLabel => Entry.EntryType switch
        {
            "SHIFT" => Entry.ShiftType switch
            {
                "MORNING" => "Ca sáng", "AFTERNOON" => "Ca chiều", "NIGHT" => "Ca tối", _ => "Ca làm việc"
            },
            "LEAVE" => "Nghỉ phép", "DAY_OFF" => "Ngày nghỉ", _ => Entry.EntryType
        };
        public string Note => Entry.Note ?? string.Empty;
    }

    public ScheduleView()
    {
        InitializeComponent();
        _client = App.Services.GetRequiredService<IWorkScheduleApiClient>();
        _drivers = App.Services.GetRequiredService<IDriverApiClient>();
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(VietnamOffset).DateTime);
        _weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        Draw();
    }

    private async void ScheduleView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        await LoadWeekAsync();
    }

    private async void PreviousWeek_Click(object sender, RoutedEventArgs e)
    {
        _weekStart = _weekStart.AddDays(-7);
        await LoadWeekAsync();
    }

    private async void NextWeek_Click(object sender, RoutedEventArgs e)
    {
        _weekStart = _weekStart.AddDays(7);
        await LoadWeekAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadWeekAsync();

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_week?.Schedule is not null) return;
        var input = await OpenEntryDialogAsync(requireShift: true);
        if (input is null) return;
        await WriteAsync(() => _client.CreateAsync(new CreateWorkScheduleRequest(_weekStart, [input])));
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_week?.Schedule is not { } schedule) return;
        var input = await OpenEntryDialogAsync();
        if (input is null) return;
        var reason = AskReasonIfPublished(schedule, "Lý do thêm mục vào lịch đã công bố");
        if (schedule.Status == "PUBLISHED" && reason is null) return;
        await WriteAsync(() => _client.AddEntryAsync(schedule.Id, new AddWorkScheduleEntryRequest(input, reason)));
    }

    private async void Holiday_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_loadSucceeded) return;
        try
        {
            var drivers = await _drivers.GetDriversAsync();
            var dialog = new HolidayDayOffDialog(drivers, _weekStart) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true || dialog.Result is null) return;
            _busy = true;
            UpdateButtons();
            var result = await _client.CreateDayOffAsync(dialog.Result);
            MessageBox.Show(Window.GetWindow(this),
                $"Đã thêm {result.CreatedEntries} mục nghỉ vào lịch của {result.WeekStarts.Count} tuần.",
                "Đã lưu ngày nghỉ lễ", MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadWeekAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Không thể lưu ngày nghỉ lễ",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (_week?.Schedule is not { } schedule || EntryGrid.SelectedItem is not EntryRow row) return;
        var input = await OpenEntryDialogAsync(row.Entry);
        if (input is null) return;
        var reason = AskReasonIfPublished(schedule, "Lý do sửa lịch đã công bố");
        if (schedule.Status == "PUBLISHED" && reason is null) return;
        await WriteAsync(() => _client.UpdateEntryAsync(schedule.Id, row.Entry.Id,
            new UpdateWorkScheduleEntryRequest(row.Entry.RowVersion, input, reason)));
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_week?.Schedule is not { } schedule || EntryGrid.SelectedItem is not EntryRow row) return;
        if (MessageBox.Show(Window.GetWindow(this),
                $"Xóa {row.TypeLabel.ToLowerInvariant()} của {row.Entry.DriverName}?\n"
                + "Nếu mục kéo dài nhiều ngày, toàn bộ khoảng thời gian của mục này sẽ bị xóa.",
                "Xác nhận xóa", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        var reason = AskReasonIfPublished(schedule, "Lý do xóa mục khỏi lịch đã công bố");
        if (schedule.Status == "PUBLISHED" && reason is null) return;
        await WriteAsync(() => _client.DeleteEntryAsync(schedule.Id, row.Entry.Id,
            new DeleteWorkScheduleEntryRequest(row.Entry.RowVersion, reason)));
    }

    private async void Publish_Click(object sender, RoutedEventArgs e)
    {
        if (_week?.Schedule is not { Status: "DRAFT" } schedule) return;
        if (MessageBox.Show(Window.GetWindow(this),
                "Công bố lịch tuần này cho tài xế?\n"
                + "Các thay đổi sau khi công bố cần nhập lý do và không được ảnh hưởng đến chuyến đã phân công.",
                "Xác nhận công bố", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await WriteAsync(() => _client.PublishAsync(schedule.Id, schedule.RowVersion));
    }

    private void EntryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void WeekScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => ScrollPage(e);

    private void EntryGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var inner = FindScrollViewer(EntryGrid);
        if (inner is not null && (e.Delta > 0 && inner.VerticalOffset > 0
            || e.Delta < 0 && inner.VerticalOffset < inner.ScrollableHeight))
            return;

        ScrollPage(e);
    }

    private void ScrollPage(MouseWheelEventArgs e)
    {
        PageScroll.ScrollToVerticalOffset(Math.Clamp(
            PageScroll.VerticalOffset - e.Delta / 3.0, 0, PageScroll.ScrollableHeight));
        e.Handled = true;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scrollViewer) return scrollViewer;
            var nested = FindScrollViewer(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private string? AskReasonIfPublished(WorkScheduleHeaderResponse schedule, string title)
    {
        if (schedule.Status != "PUBLISHED") return null;
        var dialog = new DriverActionReasonDialog(title) { Owner = Window.GetWindow(this) };
        return dialog.ShowDialog() == true ? dialog.Reason : null;
    }

    private async Task<WorkScheduleEntryInput?> OpenEntryDialogAsync(
        WorkScheduleEntryResponse? existing = null, bool requireShift = false)
    {
        try
        {
            var drivers = await _drivers.GetDriversAsync();
            var dialog = new ScheduleEntryDialog(drivers, _weekStart, existing, requireShift)
            {
                Owner = Window.GetWindow(this)
            };
            return dialog.ShowDialog() == true ? dialog.Result : null;
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Không tải được tài xế",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }

    private async Task WriteAsync(Func<Task<WorkScheduleWeekResponse>> action)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try
        {
            _week = await action();
            _loadSucceeded = true;
            Draw();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Không thể cập nhật lịch",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            await LoadWeekAsync();
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        if (CreateButton is null) return;
        var weekStartInstant = new DateTimeOffset(_weekStart.ToDateTime(TimeOnly.MinValue), VietnamOffset);
        var beforeWeek = DateTimeOffset.UtcNow < weekStartInstant;
        var hasSchedule = _week?.Schedule is not null;
        CreateButton.IsEnabled = !_busy && _loadSucceeded && !hasSchedule && beforeWeek;
        AddButton.IsEnabled = !_busy && _loadSucceeded && hasSchedule;
        HolidayButton.IsEnabled = !_busy && _loadSucceeded;
        PublishButton.IsEnabled = !_busy && _loadSucceeded && _week?.Schedule?.Status == "DRAFT" && beforeWeek;
        var selected = EntryGrid.SelectedItem as EntryRow;
        var canEdit = !_busy && _loadSucceeded && hasSchedule && selected?.Entry.StartAt > DateTimeOffset.UtcNow;
        EditButton.IsEnabled = canEdit;
        DeleteButton.IsEnabled = canEdit;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (WeekGrid is not null) Draw();
    }

    private void DetailSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (EntryGrid is not null) RefreshDetailEntries(GetVisibleWeekEntries());
    }

    private void DriverFilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingDriverFilter && EntryGrid is not null)
            RefreshDetailEntries(GetVisibleWeekEntries());
    }

    private WorkScheduleEntryResponse[] GetVisibleWeekEntries()
    {
        var keyword = SearchBox?.Text.Trim() ?? string.Empty;
        return (_week?.Entries ?? [])
            .Where(x => keyword.Length == 0
                || x.DriverName.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)
                || x.DriverCode.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private void PopulateDetailDrivers(IReadOnlyList<WorkScheduleEntryResponse> entries)
    {
        var selectedId = (DriverFilterBox.SelectedItem as DriverFilterOption)?.DriverId;
        _updatingDriverFilter = true;
        try
        {
            DriverFilterBox.Items.Clear();
            DriverFilterBox.Items.Add(new DriverFilterOption(null, "Tất cả tài xế"));
            foreach (var entry in entries.DistinctBy(x => x.DriverId).OrderBy(x => x.DriverName))
                DriverFilterBox.Items.Add(new DriverFilterOption(entry.DriverId,
                    $"{entry.DriverName} · {entry.DriverCode}"));
            DriverFilterBox.SelectedItem = DriverFilterBox.Items.Cast<DriverFilterOption>()
                .FirstOrDefault(x => x.DriverId == selectedId) ?? DriverFilterBox.Items[0];
        }
        finally
        {
            _updatingDriverFilter = false;
        }
    }

    private void RefreshDetailEntries(IReadOnlyList<WorkScheduleEntryResponse> entries)
    {
        var keyword = DetailSearchBox.Text.Trim();
        var driverId = (DriverFilterBox.SelectedItem as DriverFilterOption)?.DriverId;
        var filtered = entries.Where(x => (!driverId.HasValue || x.DriverId == driverId.Value)
            && (keyword.Length == 0
                || x.DriverName.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)
                || x.DriverCode.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        EntryGrid.ItemsSource = filtered.Select(x => new EntryRow(x)).ToArray();
        DetailCountText.Text = $"Hiển thị {filtered.Length}/{entries.Count} mục";
        UpdateButtons();
    }

    private async Task LoadWeekAsync()
    {
        var version = ++_loadVersion;
        var requestedWeek = _weekStart;
        _week = null;
        _loadSucceeded = false;
        Draw();
        InfoText.Text = "Đang tải lịch từ hệ thống...";
        try
        {
            var result = await _client.GetWeekAsync(requestedWeek);
            if (version != _loadVersion) return;
            _week = result;
            _loadSucceeded = true;
            Draw();
        }
        catch (Exception ex)
        {
            if (version != _loadVersion) return;
            Draw();
            InfoText.Text = ex.Message;
        }
    }

    private void Draw()
    {
        WeekText.Text = $"{_weekStart:dd/MM/yyyy} – {_weekStart.AddDays(6):dd/MM/yyyy}";
        StatusText.Text = _week?.Schedule?.Status switch
        {
            "DRAFT" => "Bản nháp",
            "PUBLISHED" => "Đã công bố",
            _ => "Chưa có lịch"
        };
        var entries = GetVisibleWeekEntries();
        InfoText.Text = _week?.Schedule is null
            ? "Tuần này chưa có lịch trong hệ thống."
            : $"{entries.Count(x => x.EntryType == "SHIFT")} lượt phân ca · {entries.Count(x => x.EntryType == "LEAVE")} lượt nghỉ phép · {entries.Count(x => x.EntryType == "DAY_OFF")} ngày nghỉ";

        PopulateDetailDrivers(entries);
        RefreshDetailEntries(entries);

        WeekGrid.Children.Clear();
        WeekGrid.RowDefinitions.Clear();
        WeekGrid.ColumnDefinitions.Clear();
        WeekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        for (var i = 0; i < 7; i++)
            WeekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 5; i++)
            WeekGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddCell("Ca / Ngày", 0, 0, true);
        for (var day = 0; day < 7; day++)
            AddCell($"{DayNames[day]}\n{_weekStart.AddDays(day):dd/MM}", 0, day + 1, true);
        for (var shift = 0; shift < 3; shift++)
        {
            AddCell($"{Shifts[shift].Label}\n{Shifts[shift].Time}", shift + 1, 0, true);
            for (var day = 0; day < 7; day++)
            {
                var date = _weekStart.AddDays(day);
                var closed = day == 6 || (day == 5 && shift == 2);
                var names = entries.Where(x => x.EntryType == "SHIFT"
                        && x.ShiftType == Shifts[shift].Code
                        && DateOnly.FromDateTime(x.StartAt.ToOffset(VietnamOffset).DateTime) == date)
                    .Select(x => $"{x.DriverName}\n{x.DriverCode}").ToArray();
                AddCell(names.Length > 0
                        ? (closed ? "Cần kiểm tra dữ liệu\n" : "") + string.Join("\n\n", names)
                        : closed ? "Không xếp ca" : "Chưa phân ca",
                    shift + 1, day + 1, false, closed);
            }
        }
        AddCell("Nghỉ", 4, 0, true);
        for (var day = 0; day < 7; day++)
        {
            var date = _weekStart.AddDays(day);
            var dayStart = date.ToDateTime(TimeOnly.MinValue);
            var nextDayStart = date.AddDays(1).ToDateTime(TimeOnly.MinValue);
            var names = entries.Where(x => x.EntryType is "LEAVE" or "DAY_OFF"
                    && x.StartAt.ToOffset(VietnamOffset).DateTime < nextDayStart
                    && x.EndAt.ToOffset(VietnamOffset).DateTime > dayStart)
                .Select(x => x.EntryType == "LEAVE"
                    ? $"{x.DriverName} · Nghỉ phép"
                    : $"{x.DriverName} · Ngày nghỉ{(string.IsNullOrWhiteSpace(x.Note) ? "" : $" ({x.Note})")}")
                .ToArray();
            AddCell(names.Length == 0 ? "—" : string.Join("\n", names), 4, day + 1);
        }
    }

    private void AddCell(string value, int row, int column, bool header = false, bool closed = false)
    {
        var border = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(228, 232, 240)),
            BorderThickness = new Thickness(0, 0, 1, 1),
            Background = new SolidColorBrush(header ? Color.FromRgb(241, 245, 252)
                : closed ? Color.FromRgb(249, 250, 252) : Colors.White),
            Padding = new Thickness(10),
            MinHeight = row == 0 ? 54 : 100
        };
        border.Child = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = new SolidColorBrush(closed ? Color.FromRgb(152, 162, 179) : Color.FromRgb(35, 48, 67))
        };
        Grid.SetRow(border, row);
        Grid.SetColumn(border, column);
        WeekGrid.Children.Add(border);
    }
}
