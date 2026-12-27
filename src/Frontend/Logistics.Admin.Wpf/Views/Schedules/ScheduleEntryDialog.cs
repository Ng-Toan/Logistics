using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
        public string Label
        {
            get
            {
                var vehicle = !string.IsNullOrWhiteSpace(Driver.VehicleTypeName)
                    ? $" · {Driver.VehicleTypeName}"
                    : !string.IsNullOrWhiteSpace(Driver.VehicleTypeCode)
                        ? $" · {Driver.VehicleTypeCode}"
                        : string.Empty;
                var locked = Driver.AccountStatus == "LOCKED" ? " · Đã khóa" : string.Empty;
                return $"{Driver.DriverCode} · {Driver.FullName}{vehicle}{locked}";
            }
        }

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
    private readonly Border _heavyNotice;
    private readonly TextBlock _heavyNoticeText;
    private readonly DateOnly _weekStart;
    private readonly IReadOnlyList<DriverListItemResponse> _drivers;
    private readonly long? _existingDriverId;
    private readonly bool _isNewEntry;
    private readonly Func<WorkScheduleEntryInput, Task<bool>>? _submitAsync;
    private readonly TextBlock _error;
    private readonly Button? _saveButton;
    private bool _populatingDrivers;
    private bool _initializing = true;
    private bool _isSaving;

    public bool OutcomeUnknown { get; private set; }
    public WorkScheduleEntryInput? Result { get; private set; }

    public ScheduleEntryDialog(
        IReadOnlyList<DriverListItemResponse> drivers,
        DateOnly weekStart,
        WorkScheduleEntryResponse? existing = null,
        bool requireShift = false,
        DateOnly? prefillDate = null,
        string? prefillShift = null,
        Func<WorkScheduleEntryInput, Task<bool>>? submitAsync = null)
    {
        _weekStart = weekStart;
        _drivers = drivers;
        _existingDriverId = existing?.DriverId;
        _isNewEntry = existing is null;
        _submitAsync = submitAsync;
        Title = existing is null ? "Thêm phân ca hoặc nghỉ phép" : "Sửa mục lịch";
        Closing += (_, e) => e.Cancel = _isSaving;

        var fields = new StackPanel();
        _error = ScheduleDialogLayout.Build(
            this,
            Title,
            $"Kỳ {weekStart:dd/MM/yyyy} – {weekStart.AddDays(6):dd/MM/yyyy}",
            fields,
            Save_Click);
        _saveButton = FindName("SaveScheduleButton") as Button;

        _driver.SelectionChanged += (_, _) =>
        {
            if (!_populatingDrivers && !_initializing)
            {
                UpdateHeavyVehicleGuidance(autoSelectNight: _isNewEntry);
            }
        };
        AddField(fields, "Tài xế *", _driver);

        _heavyNoticeText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(146, 64, 14)),
            FontSize = 12.5
        };
        _heavyNotice = new Border
        {
            Name = "HeavyVehicleNotice",
            Background = new SolidColorBrush(Color.FromRgb(254, 243, 199)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(252, 211, 77)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 2, 0, 10),
            Visibility = Visibility.Collapsed,
            Child = _heavyNoticeText
        };
        fields.Children.Add(_heavyNotice);
        RegisterName("HeavyVehicleNotice", _heavyNotice);

        _kind.Items.Add(new Option("SHIFT", "Ca làm việc"));
        if (!requireShift)
        {
            _kind.Items.Add(new Option("LEAVE", "Nghỉ phép"));
            if (existing?.EntryType == "DAY_OFF")
            {
                _kind.Items.Add(new Option("DAY_OFF", "Ngày nghỉ"));
            }
        }
        _kind.IsEnabled = !requireShift;
        _kind.SelectionChanged += (_, _) =>
        {
            if (!_initializing)
            {
                UpdateControls();
            }
        };
        AddField(fields, "Loại mục lịch", _kind);

        _shift.Items.Add(new Option("MORNING", "Ca sáng · 06:00–14:00"));
        _shift.Items.Add(new Option("AFTERNOON", "Ca chiều · 14:00–22:00"));
        _shift.Items.Add(new Option("NIGHT", "Ca tối · 22:00–06:00 hôm sau"));
        _shift.SelectionChanged += (_, _) =>
        {
            if (!_initializing)
            {
                UpdateHeavyVehicleGuidance(autoSelectNight: false);
            }
        };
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
            Text = "Ca làm việc chỉ dành cho tài xế đang làm và tài khoản hoạt động. Xe từ 2,5 tấn (2.500 kg) trở lên chỉ được xếp Ca tối (22:00–06:00). Tài khoản đã khóa vẫn có thể ghi nhận nghỉ phép hoặc ngày nghỉ.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.DimGray,
            Margin = new Thickness(0, 8, 0, 0)
        });

        _kind.SelectedIndex = 0;
        _shift.SelectedIndex = 0;
        PopulateDriversForKind(isShift: true);

        if (existing is not null)
        {
            _kind.SelectedItem = _kind.Items.Cast<Option>()
                .FirstOrDefault(x => x.Code == existing.EntryType) ?? _kind.Items[0];
            PopulateDriversForKind(isShift: existing.EntryType == "SHIFT");
            _driver.SelectedItem = _driver.Items.Cast<DriverOption>()
                .FirstOrDefault(x => x.Driver.Id == existing.DriverId);
            _shift.SelectedItem = _shift.Items.Cast<Option>()
                .FirstOrDefault(x => x.Code == existing.ShiftType) ?? _shift.Items[0];
            var localStart = existing.StartAt.ToOffset(TimeSpan.FromHours(7));
            var localEnd = existing.EndAt.ToOffset(TimeSpan.FromHours(7));
            _startDate.SelectedDate = localStart.Date;
            _endDate.SelectedDate = localEnd.Date;
            _startTime.Text = localStart.ToString("HH:mm", CultureInfo.InvariantCulture);
            _endTime.Text = localEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
            _note.Text = existing.Note ?? string.Empty;
        }
        else
        {
            if (prefillDate.HasValue && prefillDate.Value >= weekStart && prefillDate.Value <= weekStart.AddDays(6))
            {
                var targetDate = prefillDate.Value.ToDateTime(TimeOnly.MinValue);
                _startDate.SelectedDate = targetDate;
                _endDate.SelectedDate = targetDate;
            }

            if (!string.IsNullOrWhiteSpace(prefillShift))
            {
                var normalizedShift = prefillShift.Trim().ToUpperInvariant();
                _shift.SelectedItem = _shift.Items.Cast<Option>()
                    .FirstOrDefault(x => x.Code == normalizedShift) ?? _shift.Items[0];
            }

            // Pick the first driver compatible with the prefilled shift when creating a new entry.
            var initialShift = (_shift.SelectedItem as Option)?.Code;
            var compatibleDriver = _driver.Items.Cast<DriverOption>()
                .FirstOrDefault(d => WorkScheduleShiftRules.IsShiftAllowedForVehicle(
                    "SHIFT",
                    initialShift,
                    d.Driver.VehicleTypeCode,
                    d.Driver.VehicleTypeMaxWeightKg));
            _driver.SelectedItem = compatibleDriver ?? (_driver.Items.Count > 0 ? _driver.Items[0] : null);
        }

        _initializing = false;
        UpdateControls(preserveDriverSelection: true);
        UpdateHeavyVehicleGuidance(autoSelectNight: _isNewEntry);
    }

    private void AddField(Panel panel, string label, Control control)
    {
        var name = ReferenceEquals(control, _driver) ? "ScheduleDriverBox"
            : ReferenceEquals(control, _kind) ? "EntryKindBox"
            : ReferenceEquals(control, _shift) ? "ShiftBox"
            : ReferenceEquals(control, _startDate) ? "StartDateBox"
            : ReferenceEquals(control, _endDate) ? "EndDateBox"
            : ReferenceEquals(control, _startTime) ? "StartTimeBox"
            : ReferenceEquals(control, _endTime) ? "EndTimeBox"
            : "NoteBox";
        ScheduleDialogLayout.Field(this, panel, label, name, control);
    }

    private void UpdateControls(bool preserveDriverSelection = false)
    {
        var code = (_kind.SelectedItem as Option)?.Code;
        var shift = code == "SHIFT";
        if (!preserveDriverSelection)
        {
            PopulateDriversForKind(shift);
        }

        _shift.IsEnabled = shift;
        _endDate.IsEnabled = !shift;
        _startTime.IsEnabled = code == "LEAVE";
        _endTime.IsEnabled = code == "LEAVE";
        UpdateHeavyVehicleGuidance(autoSelectNight: false);
    }

    private void PopulateDriversForKind(bool isShift)
    {
        if (_populatingDrivers)
        {
            return;
        }

        _populatingDrivers = true;
        try
        {
            var selectedId = (_driver.SelectedItem as DriverOption)?.Driver.Id ?? _existingDriverId;
            _driver.Items.Clear();
            foreach (var item in _drivers
                .Where(d => d.EmploymentStatus != "TERMINATED"
                    && (!isShift || (d.EmploymentStatus == "ACTIVE" && d.AccountStatus == "ACTIVE") || d.Id == _existingDriverId))
                .OrderByDescending(d => d.Id))
            {
                _driver.Items.Add(new DriverOption(item));
            }

            _driver.SelectedItem = _driver.Items.Cast<DriverOption>()
                .FirstOrDefault(d => d.Driver.Id == selectedId);
        }
        finally
        {
            _populatingDrivers = false;
        }
    }

    private void UpdateHeavyVehicleGuidance(bool autoSelectNight)
    {
        var kindCode = (_kind.SelectedItem as Option)?.Code;
        if (kindCode != "SHIFT" || _driver.SelectedItem is not DriverOption selected)
        {
            _heavyNotice.Visibility = Visibility.Collapsed;
            return;
        }

        var isHeavy = WorkScheduleShiftRules.IsNightShiftOnlyVehicle(
            selected.Driver.VehicleTypeCode,
            selected.Driver.VehicleTypeMaxWeightKg);
        if (!isHeavy)
        {
            _heavyNotice.Visibility = Visibility.Collapsed;
            return;
        }

        if (autoSelectNight)
        {
            var nightOption = _shift.Items.Cast<Option>().FirstOrDefault(x => x.Code == "NIGHT");
            if (nightOption is not null && !ReferenceEquals(_shift.SelectedItem, nightOption))
            {
                _shift.SelectedItem = nightOption;
            }
        }

        var currentShift = (_shift.SelectedItem as Option)?.Code;
        _heavyNoticeText.Text = string.Equals(currentShift, "NIGHT", StringComparison.OrdinalIgnoreCase)
            ? WorkScheduleShiftRules.HeavyVehicleNightOnlyMessage(selected.Driver.FullName)
            : WorkScheduleShiftRules.HeavyVehicleNightOnlyMessage(selected.Driver.FullName)
                + " Vui lòng chọn Ca tối hoặc chuyển sang Nghỉ phép.";
        _heavyNotice.Visibility = Visibility.Visible;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_isSaving || OutcomeUnknown)
        {
            return;
        }

        ScheduleDialogLayout.Error(_error, null);
        if (_driver.SelectedItem is not DriverOption selectedDriver
            || _kind.SelectedItem is not Option kind
            || _startDate.SelectedDate is not DateTime startDate)
        {
            ScheduleDialogLayout.Error(_error, "Hãy chọn tài xế, loại mục lịch và ngày bắt đầu.");
            return;
        }

        if (kind.Code == "SHIFT"
            && (selectedDriver.Driver.AccountStatus != "ACTIVE"
                || selectedDriver.Driver.EmploymentStatus != "ACTIVE"))
        {
            ScheduleDialogLayout.Error(
                _error,
                "Chỉ tài xế đang làm và tài khoản hoạt động mới được phân ca. Hãy kiểm tra trạng thái tài xế và tài khoản trước khi phân ca.");
            return;
        }

        DateTimeOffset start;
        DateTimeOffset end;
        string? shiftCode = null;
        if (kind.Code == "SHIFT")
        {
            if (_shift.SelectedItem is not Option selectedShift)
            {
                return;
            }

            shiftCode = selectedShift.Code;
            if (!WorkScheduleShiftRules.IsShiftAllowedForVehicle(
                    kind.Code,
                    shiftCode,
                    selectedDriver.Driver.VehicleTypeCode,
                    selectedDriver.Driver.VehicleTypeMaxWeightKg))
            {
                ScheduleDialogLayout.Error(
                    _error,
                    WorkScheduleShiftRules.HeavyVehicleNightOnlyMessage(selectedDriver.Driver.FullName));
                return;
            }

            if (startDate.DayOfWeek == DayOfWeek.Sunday
                || (startDate.DayOfWeek == DayOfWeek.Saturday && shiftCode == "NIGHT"))
            {
                ScheduleDialogLayout.Error(_error, "Chủ nhật và ca tối thứ Bảy không được xếp tài xế.");
                return;
            }

            var startHour = shiftCode switch
            {
                "MORNING" => 6,
                "AFTERNOON" => 14,
                _ => 22
            };
            start = new DateTimeOffset(startDate.Date.AddHours(startHour), TimeSpan.FromHours(7));
            end = start.AddHours(8);
        }
        else if (kind.Code == "DAY_OFF")
        {
            if (_endDate.SelectedDate is not DateTime endDate || endDate.Date < startDate.Date)
            {
                ScheduleDialogLayout.Error(_error, "Ngày kết thúc phải bằng hoặc sau ngày bắt đầu.");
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
                ScheduleDialogLayout.Error(_error, "Hãy chọn ngày hợp lệ và nhập giờ nghỉ theo dạng HH:mm.");
                return;
            }

            start = new DateTimeOffset(startDate.Date.Add(startTime.ToTimeSpan()), TimeSpan.FromHours(7));
            end = new DateTimeOffset(endDate.Date.Add(endTime.ToTimeSpan()), TimeSpan.FromHours(7));
            if (end <= start)
            {
                ScheduleDialogLayout.Error(_error, "Giờ kết thúc phải sau giờ bắt đầu.");
                return;
            }
        }

        if (start <= DateTimeOffset.UtcNow
            || DateOnly.FromDateTime(start.Date) < _weekStart
            || DateOnly.FromDateTime(end.Date) > _weekStart.AddDays(6))
        {
            ScheduleDialogLayout.Error(_error, "Chỉ được thêm hoặc sửa mục chưa bắt đầu và nằm trong tuần đã chọn.");
            return;
        }

        Result = new WorkScheduleEntryInput(
            selectedDriver.Driver.Id,
            kind.Code,
            shiftCode,
            start,
            end,
            _note.Text.Trim());
        if (_submitAsync is null)
        {
            DialogResult = true;
            return;
        }

        _isSaving = true;
        if (_saveButton is not null)
        {
            _saveButton.IsEnabled = false;
        }

        try
        {
            if (await _submitAsync(Result))
            {
                _isSaving = false;
                DialogResult = true;
            }
        }
        catch (Logistics.Admin.Wpf.Services.AuthenticationApiException ex)
        {
            if (ex.OutcomeUnknown)
            {
                OutcomeUnknown = true;
                ScheduleDialogLayout.Error(
                    _error,
                    ex.Message + " Dữ liệu đã nhập được giữ lại; hãy đóng cửa sổ và bấm Làm mới để đối chiếu.");
            }
            else
            {
                ScheduleDialogLayout.Error(_error, ex.Message);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            OutcomeUnknown = true;
            ScheduleDialogLayout.Error(
                _error,
                "Chưa xác định được kết quả lưu mục lịch. Dữ liệu đã nhập được giữ lại; hãy đóng cửa sổ và bấm Làm mới để đối chiếu.");
        }
        finally
        {
            _isSaving = false;
            if (_saveButton is not null)
            {
                _saveButton.IsEnabled = !OutcomeUnknown;
            }
        }
    }
}
