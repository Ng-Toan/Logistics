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
        public string Label => $"{Driver.DriverCode} · {Driver.FullName}{(Driver.AccountStatus == "LOCKED" ? " · Đã khóa" : "")}";
        public override string ToString() => Label;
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
    private readonly IReadOnlyList<DriverListItemResponse> _drivers;
    private readonly long? _existingDriverId;
    private readonly TextBlock _error;
    private bool _populatingDrivers;

    public WorkScheduleEntryInput? Result { get; private set; }

    public ScheduleEntryDialog(
        IReadOnlyList<DriverListItemResponse> drivers,
        DateOnly weekStart,
        WorkScheduleEntryResponse? existing = null,
        bool requireShift = false)
    {
        _weekStart = weekStart;
        _drivers = drivers;
        _existingDriverId = existing?.DriverId;
        Title = existing is null ? "Thêm phân ca hoặc nghỉ phép" : "Sửa mục lịch";
        var fields = new StackPanel();
        _error = ScheduleDialogLayout.Build(this,Title,$"Kỳ {weekStart:dd/MM/yyyy} – {weekStart.AddDays(6):dd/MM/yyyy}",fields,Save_Click);
        AddField(fields, "Tài xế *", _driver);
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
            Text = "Ca làm việc chỉ dành cho tài xế đang làm và tài khoản hoạt động. Tài khoản đã khóa vẫn có thể ghi nhận nghỉ phép hoặc ngày nghỉ.",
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

    private void AddField(Panel panel, string label, Control control)
    {
        var name = ReferenceEquals(control,_driver) ? "ScheduleDriverBox" : ReferenceEquals(control,_kind) ? "EntryKindBox"
            : ReferenceEquals(control,_shift) ? "ShiftBox" : ReferenceEquals(control,_startDate) ? "StartDateBox"
            : ReferenceEquals(control,_endDate) ? "EndDateBox" : ReferenceEquals(control,_startTime) ? "StartTimeBox"
            : ReferenceEquals(control,_endTime) ? "EndTimeBox" : "NoteBox";
        ScheduleDialogLayout.Field(this,panel,label,name,control);
    }

    private void UpdateControls()
    {
        var code = (_kind.SelectedItem as Option)?.Code;
        var shift = code == "SHIFT";
        if (!_populatingDrivers)
        {
            _populatingDrivers = true;
            var selectedId = (_driver.SelectedItem as DriverOption)?.Driver.Id ?? _existingDriverId;
            _driver.Items.Clear();
            foreach (var item in _drivers.Where(d => d.EmploymentStatus != "TERMINATED"
                && (!shift || d.EmploymentStatus == "ACTIVE" && d.AccountStatus == "ACTIVE" || d.Id == _existingDriverId)).OrderByDescending(d => d.Id))
                _driver.Items.Add(new DriverOption(item));
            _driver.SelectedItem = _driver.Items.Cast<DriverOption>().FirstOrDefault(d => d.Driver.Id == selectedId);
            _populatingDrivers = false;
        }
        _shift.IsEnabled = shift;
        _endDate.IsEnabled = !shift;
        _startTime.IsEnabled = code == "LEAVE";
        _endTime.IsEnabled = code == "LEAVE";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ScheduleDialogLayout.Error(_error,null);
        if (_driver.SelectedItem is not DriverOption selectedDriver
            || _kind.SelectedItem is not Option kind
            || _startDate.SelectedDate is not DateTime startDate)
        {
            ScheduleDialogLayout.Error(_error,"Hãy chọn tài xế, loại mục lịch và ngày bắt đầu.");
            return;
        }
        if (kind.Code == "SHIFT" && (selectedDriver.Driver.AccountStatus != "ACTIVE" || selectedDriver.Driver.EmploymentStatus != "ACTIVE"))
        {
            ScheduleDialogLayout.Error(_error,"Chỉ tài xế đang làm và tài khoản hoạt động mới được phân ca. Hãy kiểm tra trạng thái tài xế và tài khoản trước khi phân ca.");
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
                ScheduleDialogLayout.Error(_error,"Chủ nhật và ca tối thứ Bảy không được xếp tài xế.");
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
                ScheduleDialogLayout.Error(_error,"Ngày kết thúc phải bằng hoặc sau ngày bắt đầu.");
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
                ScheduleDialogLayout.Error(_error,"Hãy chọn ngày hợp lệ và nhập giờ nghỉ theo dạng HH:mm.");
                return;
            }
            start = new DateTimeOffset(startDate.Date.Add(startTime.ToTimeSpan()), TimeSpan.FromHours(7));
            end = new DateTimeOffset(endDate.Date.Add(endTime.ToTimeSpan()), TimeSpan.FromHours(7));
            if (end <= start)
            {
                ScheduleDialogLayout.Error(_error,"Giờ kết thúc phải sau giờ bắt đầu.");
                return;
            }
        }
        if (start <= DateTimeOffset.UtcNow
            || DateOnly.FromDateTime(start.Date) < _weekStart
            || DateOnly.FromDateTime(end.Date) > _weekStart.AddDays(6))
        {
            ScheduleDialogLayout.Error(_error,"Chỉ được thêm hoặc sửa mục chưa bắt đầu và nằm trong tuần đã chọn.");
            return;
        }
        Result = new WorkScheduleEntryInput(
            selectedDriver.Driver.Id, kind.Code, shiftCode, start, end, _note.Text.Trim());
        DialogResult = true;
    }
}
