using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Schedules;

namespace Logistics.Admin.Wpf.Views.Schedules;

internal sealed class ScheduleEntryDialog : Window
{
    private sealed record Option(string Code, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record DriverOption(DriverListItemResponse Driver)
    {
        public override string ToString() => $"{Driver.DriverCode} · {Driver.FullName}";
    }

    private readonly ComboBox _driver = new();
    private readonly ComboBox _kind = new();
    private readonly ComboBox _shift = new();
    private readonly DatePicker _startDate = new();
    private readonly DatePicker _endDate = new();
    private readonly TextBox _startTime = new() { Text = "00:00" };
    private readonly TextBox _endTime = new() { Text = "23:59" };
    private readonly TextBox _note = new();
    private readonly DateOnly _weekStart;

    public WorkScheduleEntryInput? Result { get; private set; }

    public ScheduleEntryDialog(
        IReadOnlyList<DriverListItemResponse> drivers,
        DateOnly weekStart,
        WorkScheduleEntryResponse? existing = null,
        bool requireShift = false)
    {
        _weekStart = weekStart;
        Title = existing is null ? "Thêm phân ca hoặc nghỉ phép" : "Sửa mục lịch";
        Width = 500;
        Height = 630;
        MinWidth = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = System.Windows.Media.Brushes.White;

        var root = new DockPanel { Margin = new Thickness(22) };
        Content = root;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        var cancel = new Button { Content = "Hủy", Width = 90, Margin = new Thickness(0, 12, 8, 0), Padding = new Thickness(8) };
        cancel.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(cancel);
        var save = new Button { Content = "Lưu", Width = 90, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(8) };
        save.Click += Save_Click;
        buttons.Children.Add(save);

        var body = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(body);
        var fields = new StackPanel();
        body.Content = fields;
        fields.Children.Add(new TextBlock
        {
            Text = $"Kỳ {weekStart:dd/MM/yyyy} – {weekStart.AddDays(6):dd/MM/yyyy}",
            FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12)
        });

        foreach (var item in drivers.Where(x => x.EmploymentStatus != "TERMINATED")
                     .OrderBy(x => x.FullName))
            _driver.Items.Add(new DriverOption(item));
        AddField(fields, "Tài xế", _driver);
        _kind.Items.Add(new Option("SHIFT", "Ca làm việc"));
        if (!requireShift)
        {
            _kind.Items.Add(new Option("LEAVE", "Nghỉ phép"));
            if (existing?.EntryType == "DAY_OFF")
                _kind.Items.Add(new Option("DAY_OFF", "Ngày nghỉ"));
        }
        _kind.IsEnabled = !requireShift;
        _kind.SelectionChanged += (_, _) => UpdateControls();
        AddField(fields, "Loại mục lịch", _kind);
        _shift.Items.Add(new Option("MORNING", "Ca sáng · 06:00–14:00"));
        _shift.Items.Add(new Option("AFTERNOON", "Ca chiều · 14:00–22:00"));
        _shift.Items.Add(new Option("NIGHT", "Ca tối · 22:00–06:00 hôm sau"));
        AddField(fields, "Ca", _shift);

        var first = weekStart.ToDateTime(TimeOnly.MinValue);
        var last = weekStart.AddDays(6).ToDateTime(TimeOnly.MinValue);
        _startDate.DisplayDateStart = first;
        _startDate.DisplayDateEnd = last;
        _endDate.DisplayDateStart = first;
        _endDate.DisplayDateEnd = last;
        _startDate.SelectedDate = first;
        _endDate.SelectedDate = first;
        AddField(fields, "Ngày bắt đầu", _startDate);
        AddField(fields, "Ngày kết thúc (dành cho nghỉ phép/ngày nghỉ)", _endDate);
        AddField(fields, "Giờ bắt đầu (HH:mm)", _startTime);
        AddField(fields, "Giờ kết thúc (HH:mm)", _endTime);
        AddField(fields, "Ghi chú", _note);
        fields.Children.Add(new TextBlock
        {
            Text = "Ca làm việc dùng giờ cố định. Nghỉ phép có thể nhập khoảng giờ; ngày nghỉ luôn tính trọn ngày.",
            TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.DimGray,
            Margin = new Thickness(0, 8, 0, 0)
        });

        _kind.SelectedIndex = 0;
        _shift.SelectedIndex = 0;
        if (existing is not null)
        {
            _driver.SelectedItem = _driver.Items.Cast<DriverOption>()
                .FirstOrDefault(x => x.Driver.Id == existing.DriverId);
            _kind.SelectedItem = _kind.Items.Cast<Option>()
                .FirstOrDefault(x => x.Code == existing.EntryType);
            _shift.SelectedItem = _shift.Items.Cast<Option>()
                .FirstOrDefault(x => x.Code == existing.ShiftType);
            var localStart = existing.StartAt.ToOffset(TimeSpan.FromHours(7));
            var localEnd = existing.EndAt.ToOffset(TimeSpan.FromHours(7));
            _startDate.SelectedDate = localStart.Date;
            _endDate.SelectedDate = localEnd.Date;
            _startTime.Text = localStart.ToString("HH:mm", CultureInfo.InvariantCulture);
            _endTime.Text = localEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
            _note.Text = existing.Note ?? string.Empty;
        }
        else _driver.SelectedIndex = _driver.Items.Count > 0 ? 0 : -1;
        UpdateControls();
    }

    private static void AddField(Panel panel, string label, Control control)
    {
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 4) });
        control.MinHeight = 30;
        panel.Children.Add(control);
    }

    private void UpdateControls()
    {
        var code = (_kind.SelectedItem as Option)?.Code;
        var shift = code == "SHIFT";
        _shift.IsEnabled = shift;
        _endDate.IsEnabled = !shift;
        _startTime.IsEnabled = code == "LEAVE";
        _endTime.IsEnabled = code == "LEAVE";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_driver.SelectedItem is not DriverOption selectedDriver
            || _kind.SelectedItem is not Option kind
            || _startDate.SelectedDate is not DateTime startDate)
        {
            MessageBox.Show(this, "Hãy chọn tài xế, loại mục lịch và ngày bắt đầu.", "Thiếu thông tin",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DateTimeOffset start;
        DateTimeOffset end;
        string? shiftCode = null;
        if (kind.Code == "SHIFT")
        {
            if (_shift.SelectedItem is not Option selectedShift) return;
            shiftCode = selectedShift.Code;
            if (startDate.DayOfWeek == DayOfWeek.Sunday
                || (startDate.DayOfWeek == DayOfWeek.Saturday && shiftCode == "NIGHT"))
            {
                MessageBox.Show(this, "Chủ nhật và ca tối thứ Bảy không được xếp tài xế.", "Không thể xếp ca",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var startHour = shiftCode switch { "MORNING" => 6, "AFTERNOON" => 14, _ => 22 };
            start = new DateTimeOffset(startDate.Date.AddHours(startHour), TimeSpan.FromHours(7));
            end = start.AddHours(8);
        }
        else if (kind.Code == "DAY_OFF")
        {
            if (_endDate.SelectedDate is not DateTime endDate || endDate.Date < startDate.Date)
            {
                MessageBox.Show(this, "Ngày kết thúc phải bằng hoặc sau ngày bắt đầu.", "Ngày kết thúc chưa đúng",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            start = new DateTimeOffset(startDate.Date, TimeSpan.FromHours(7));
            end = new DateTimeOffset(endDate.Date, TimeSpan.FromHours(7)).AddDays(1).AddTicks(-10);
        }
        else
        {
            if (_endDate.SelectedDate is not DateTime endDate
                || !TimeOnly.TryParseExact(_startTime.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var startTime)
                || !TimeOnly.TryParseExact(_endTime.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var endTime))
            {
                MessageBox.Show(this, "Hãy chọn ngày hợp lệ và nhập giờ nghỉ theo dạng HH:mm.", "Ngày giờ chưa đúng",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            start = new DateTimeOffset(startDate.Date.Add(startTime.ToTimeSpan()), TimeSpan.FromHours(7));
            end = new DateTimeOffset(endDate.Date.Add(endTime.ToTimeSpan()), TimeSpan.FromHours(7));
            if (end <= start)
            {
                MessageBox.Show(this, "Giờ kết thúc phải sau giờ bắt đầu.", "Khoảng giờ chưa đúng",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        if (start <= DateTimeOffset.UtcNow
            || DateOnly.FromDateTime(start.Date) < _weekStart
            || DateOnly.FromDateTime(end.Date) > _weekStart.AddDays(6))
        {
            MessageBox.Show(this, "Chỉ được thêm hoặc sửa mục chưa bắt đầu và nằm trong tuần đã chọn.",
                "Ngoài thời gian cho phép", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Result = new WorkScheduleEntryInput(
            selectedDriver.Driver.Id, kind.Code, shiftCode, start, end, _note.Text.Trim());
        DialogResult = true;
    }
}
