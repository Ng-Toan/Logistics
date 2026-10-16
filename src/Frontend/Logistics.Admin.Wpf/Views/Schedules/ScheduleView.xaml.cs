using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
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
    private DateOnly _weekStart;
    private WorkScheduleWeekResponse? _week;
    private bool _loaded;
    private int _loadVersion;

    public ScheduleView()
    {
        InitializeComponent();
        _client = App.Services.GetRequiredService<IWorkScheduleApiClient>();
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

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (WeekGrid is not null) Draw();
    }

    private async Task LoadWeekAsync()
    {
        var version = ++_loadVersion;
        var requestedWeek = _weekStart;
        _week = null;
        Draw();
        InfoText.Text = "Đang tải lịch từ hệ thống...";
        try
        {
            var result = await _client.GetWeekAsync(requestedWeek);
            if (version != _loadVersion) return;
            _week = result;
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
        var keyword = SearchBox?.Text.Trim() ?? string.Empty;
        var entries = (_week?.Entries ?? [])
            .Where(x => keyword.Length == 0
                || x.DriverName.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)
                || x.DriverCode.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        InfoText.Text = _week?.Schedule is null
            ? "Tuần này chưa có lịch trong hệ thống."
            : $"{entries.Count(x => x.EntryType == "SHIFT")} lượt phân ca · {entries.Count(x => x.EntryType == "LEAVE")} lượt nghỉ phép · {entries.Count(x => x.EntryType == "DAY_OFF")} ngày nghỉ";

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
                .Select(x => $"{x.DriverName} · {(x.EntryType == "LEAVE" ? "Nghỉ phép" : "Ngày nghỉ")}").ToArray();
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
