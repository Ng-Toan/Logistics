using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Payroll;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Payroll;

public partial class PayrollView : UserControl
{
    private sealed record DriverDisplay(DriverPayrollRow Row)
    {
        public string Driver => $"{Row.DriverCode} · {Row.DriverName}";
        public string Attendance => $"{Row.Confirmed}/{Row.AttendanceCount}";
        public string State => Row.Status switch
        {
            "DRAFT" => "Bản nháp", "APPROVED" => "Đã chốt", "PAID" => "Đã trả", _ => "Chưa lập"
        };
    }
    private sealed record AttendanceDisplay(PayrollAttendanceRow Row)
    {
        public string Schedule => $"{Row.Kind switch
        {
            "Leave" => "Nghỉ phép", "DayOff" => "Ngày nghỉ",
            _ => Row.Shift switch { "Morning" => "Ca sáng", "Afternoon" => "Ca chiều", _ => "Ca tối" }
        }} · {DisplayTime(Row.From)} – {DisplayTime(Row.To)}";
        public string Confirmation => DescribeAttendance(Row);
    }

    internal static string DescribeAttendance(PayrollAttendanceRow row)
    {
        if (!row.Confirmed) return "Chưa xác nhận";

        List<string> values = [];
        if (row.WorkStart is { } workStart && row.WorkEnd is { } workEnd)
            values.Add($"Làm {(workEnd - workStart).TotalHours:0.##} giờ");
        if (row.PaidLeaveStart is { } leaveStart && row.PaidLeaveEnd is { } leaveEnd)
            values.Add($"Nghỉ hưởng lương {(leaveEnd - leaveStart).TotalHours:0.##} giờ");
        if (values.Count > 0) return string.Join(" · ", values);
        return row.Kind == "DayOff" ? "Không có giờ hưởng lương" : "Nghỉ không lương";
    }

    private static readonly TimeSpan Vietnam = TimeSpan.FromHours(7);
    private static readonly CultureInfo Vi = CultureInfo.GetCultureInfo("vi-VN");
    private const string ClockText = "yyyy-MM-dd HH:mm";
    private static DateOnly LocalToday => DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(Vietnam).DateTime);
    private Log37ApiClient Api => App.Services.GetRequiredService<Log37ApiClient>();
    private DateOnly _month = new(LocalToday.Year, LocalToday.Month, 1);
    private IReadOnlyList<DriverPayrollRow> _rows = [];
    private DriverPayrollDetail? _detail;
    private readonly DispatcherTimer _filterDelay = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _busy, _isSelecting;
    private Guid _supplementOperation;
    private (long Driver, DateOnly Month, decimal Amount, string Reason)? _supplementPayload;

    public PayrollView()
    {
        InitializeComponent();
        UpdateActions();
        _filterDelay.Tick += ApplySearchAsync;
        Unloaded += (_, _) => _filterDelay.Stop();
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync(long? preserveDriver = null)
    {
        await RunAsync(async () =>
        {
            MonthLabel.Text = _month.ToString("MM/yyyy", Vi);
            var selected = preserveDriver ?? (DriverGrid.SelectedItem as DriverDisplay)?.Row.DriverId;
            _rows = await Api.PayrollAsync(_month);
            ApplyFilter(selected);
            var driver = (DriverGrid.SelectedItem as DriverDisplay)?.Row.DriverId;
            ShowDetail(driver is { } id ? await Api.DetailAsync(id, _month) : null);
            return _rows.Count == 0 ? "Kỳ này chưa có tài xế trong danh sách." : "";
        });
    }

    private void ApplyFilter(long? selected)
    {
        _isSelecting = true;
        try
        {
            var value = Search.Text.Trim();
            var filtered = _rows.Where(r => r.DriverCode.Contains(value, StringComparison.OrdinalIgnoreCase)
                || Vi.CompareInfo.IndexOf(r.DriverName, value, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0)
                .Select(r => new DriverDisplay(r)).ToArray();
            DriverGrid.ItemsSource = filtered;
            DriverGrid.SelectedItem = filtered.FirstOrDefault(r => r.Row.DriverId == selected) ?? filtered.FirstOrDefault();
        }
        finally { _isSelecting = false; }
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _filterDelay.Stop();
        _filterDelay.Start();
    }

    private async void ApplySearchAsync(object? sender, EventArgs e)
    {
        if (_busy) return;
        _filterDelay.Stop();
        var selected = (DriverGrid.SelectedItem as DriverDisplay)?.Row.DriverId;
        ApplyFilter(selected);
        if ((DriverGrid.SelectedItem as DriverDisplay)?.Row.DriverId != selected)
            await LoadSelectedAsync();
    }

    private async void Driver_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isSelecting && !_busy) await LoadSelectedAsync();
    }

    private async Task LoadSelectedAsync()
    {
        if (DriverGrid.SelectedItem is not DriverDisplay display) { ShowDetail(null); return; }
        ShowDetail(null);
        await RunAsync(async () => { ShowDetail(await Api.DetailAsync(display.Row.DriverId, _month)); return ""; });
    }

    private void Table_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not DataGrid table || e.Delta == 0) return;
        if (table.Template.FindName("DG_ScrollViewer", table) is ScrollViewer inner
            && (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight))
            return;

        PageScroll.ScrollToVerticalOffset(Math.Clamp(PageScroll.VerticalOffset - e.Delta / 3.0, 0, PageScroll.ScrollableHeight));
        e.Handled = true;
    }

    private async void Month_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { CommandParameter: string step } || !int.TryParse(step, out var offset)) return;
        _month = _month.AddMonths(offset);
        ShowDetail(null);
        await LoadAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private void Attendance_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded) UpdateActions(); }

    private void ShowDetail(DriverPayrollDetail? detail)
    {
        _detail = detail;
        DetailTitle.Text = detail is null ? "Chọn tài xế để xem công và lương" : $"{detail.Header.DriverCode} · {detail.Header.DriverName}";
        AttendanceGrid.ItemsSource = detail?.Attendance.Select(r => new AttendanceDisplay(r)).ToArray();
        SalaryGrid.ItemsSource = detail?.SalaryRates;
        SupplementGrid.ItemsSource = detail?.Supplements;
        DetailSummary.Text = detail?.Amounts is { } amount
            ? $"Lương tháng {amount.MonthlyVnd:N0}đ · {amount.StandardHours:0.##} giờ chuẩn · {amount.WorkedHours:0.##} giờ làm · {amount.PaidLeaveHours:0.##} giờ nghỉ có lương · {amount.NightHours:0.##} giờ đêm"
            : "";
        if (detail is { HiredAt: null })
            DetailSummary.Text += " · Cần bổ sung ngày vào làm trước khi chốt.";
        if (detail is { HasUnpublishedWeeks: true })
            DetailSummary.Text += " · Kỳ còn tuần chưa có lịch công bố.";
        if (detail is not null && !detail.SalaryRates.Any(r => r.EffectiveMonth <= _month))
            DetailSummary.Text += " · Chưa có mức lương áp dụng trong kỳ.";
        var missing = detail?.Attendance.FirstOrDefault(r => !r.Confirmed);
        if (missing is not null)
            DetailSummary.Text += $" · Thiếu xác nhận từ {missing.WorkDate:dd/MM/yyyy}.";
        UpdateActions();
    }

    private void UpdateActions()
    {
        if (DraftButton is null) return;
        var available = !_busy && _detail is not null;
        var state = _detail?.Header.Status;
        DraftButton.IsEnabled = available && state is "NEW" or "DRAFT";
        DraftButton.Content = state == "DRAFT" ? "Cập nhật nháp" : "Lập nháp";
        ApproveButton.IsEnabled = available && state == "DRAFT" && _detail!.Amounts is not null && _detail.HiredAt is not null
            && !_detail.HasUnpublishedWeeks && _detail.Header.AttendanceCount > 0
            && _detail.Header.Confirmed == _detail.Header.AttendanceCount && _month.AddMonths(1) <= LocalToday;
        ReopenButton.IsEnabled = PaidButton.IsEnabled = available && state == "APPROVED";
        SupplementButton.IsEnabled = available && state == "PAID";
        SalaryButton.IsEnabled = available;
        var selected = (AttendanceGrid.SelectedItem as AttendanceDisplay)?.Row;
        AttendanceButton.IsEnabled = available && selected?.CanEdit == true;
        WeekButton.IsEnabled = available && selected is not null && _detail!.Attendance.Any(r =>
            r.WeekStart == selected.WeekStart && r.Kind == "Shift" && r.CanEdit && !r.Confirmed);
        DriverGrid.IsEnabled = !_busy;
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _detail is not { } detail || sender is not Button { CommandParameter: string action }) return;
        var row = (AttendanceGrid.SelectedItem as AttendanceDisplay)?.Row;
        var input = ReadInput(action, detail, row);
        if (input is null) return;
        await RunAsync(async () =>
        {
            var current = await Api.PayrollCommandAsync(detail.Header.DriverId, _month, action, input);
            if (action == "supplements") _supplementPayload = null;
            _rows = _rows.Select(r => r.DriverId == current.Header.DriverId ? current.Header : r).ToArray();
            ApplyFilter(current.Header.DriverId);
            ShowDetail(current);
            if (action == "attendance" && row is not null &&
                AttendanceGrid.Items.OfType<AttendanceDisplay>().FirstOrDefault(item =>
                    item.Row.EntryId == row.EntryId && item.Row.WorkDate == row.WorkDate) is { Row.Confirmed: true } saved)
            {
                AttendanceGrid.SelectedItem = saved;
                AttendanceGrid.ScrollIntoView(saved);
                return $"Đã xác nhận ngày {saved.Row.WorkDate:dd/MM/yyyy} · {saved.Confirmation}.";
            }

            return action switch
            {
                "approve" => "Đã chốt lương.", "reopen" => "Đã mở lại phiếu lương.",
                "paid" => "Đã ghi nhận thanh toán.", "draft" => "Đã lưu nháp.",
                "salary-rates" => "Đã lưu mức lương.", "supplements" => "Đã ghi khoản trả bổ sung.",
                _ => "Đã xác nhận công."
            };
        });
    }

    private object? ReadInput(string action, DriverPayrollDetail detail, PayrollAttendanceRow? row)
    {
        var header = detail.Header;
        switch (action)
        {
            case "draft":
            {
                var hours = header.StandardHours ?? detail.SuggestedStandardHours;
                var values = Ask("Lập bảng lương nháp", "Nhập giờ công chuẩn của cả tháng để quy đổi lương.",
                    [("Giờ công chuẩn", hours == 0 ? "" : hours.ToString("0.##", Vi))],
                    v => Number(v[0], out var n) && n is >= 1 and <= 744 && decimal.Round(n, 2) == n ? null : "Nhập số giờ từ 1 đến 744, tối đa hai số lẻ.");
                return values is null ? null : new SavePayrollDraft(Parse(values[0]), header.StatementVersion);
            }
            case "salary-rates":
            {
                var date = detail.SalaryRates.Count == 0 ? _month : new DateOnly(LocalToday.Year, LocalToday.Month, 1).AddMonths(1);
                var values = Ask("Thiết lập lương", "Mức điều chỉnh có hiệu lực sớm nhất từ ngày đầu tháng sau.",
                    [("Tháng hiệu lực (MM/yyyy)", date.ToString("MM/yyyy", Vi)), ("Lương tháng (đ)", ""),
                     ("Tỷ lệ cộng làm đêm (%)", ((detail.SalaryRates.FirstOrDefault()?.NightPremiumRate ?? 0.30m) * 100).ToString("0.##", Vi))],
                    v => DateOnly.TryParseExact("01/" + v[0], "dd/MM/yyyy", Vi, DateTimeStyles.None, out _)
                        && WholeMoney(v[1]) && Number(v[2], out var night) && night is >= 30 and <= 1000 && decimal.Round(night, 2) == night
                        ? null : "Nhập tháng, lương bằng số nguyên dương và tỷ lệ đêm từ 30%.");
                if (values is null) return null;
                return new SaveDriverSalaryRate(DateOnly.ParseExact("01/" + values[0], "dd/MM/yyyy", Vi), Parse(values[1]), Parse(values[2]) / 100);
            }
            case "confirm-week" when row is not null:
                return Confirm("Xác nhận đủ công theo lịch cho các ca làm đã kết thúc và còn thiếu xác nhận trong tuần này?")
                    ? new ConfirmPayrollWeek(row.WeekStart) : null;
            case "attendance" when row is not null:
                return ReadAttendance(row);
            case "approve" when header.StatementVersion is { } approve:
                return Confirm("Chốt bảng lương của tài xế này?") ? new PayrollVersionCommand(approve, null, detail.CalculationBasis) : null;
            case "paid" when header.StatementVersion is { } paid:
                return Confirm("Xác nhận khoản lương trên phiếu đã được thanh toán?") ? new PayrollVersionCommand(paid, null) : null;
            case "reopen" when header.StatementVersion is { } reopen:
            {
                var values = Ask("Mở lại bảng lương", "Lý do sẽ được lưu vào lịch sử thao tác.",
                    [("Lý do", "")], v => string.IsNullOrWhiteSpace(v[0]) ? "Nhập lý do mở lại." : null);
                return values is null ? null : new PayrollVersionCommand(reopen, values[0]);
            }
            case "supplements":
            {
                var values = Ask("Ghi nhận khoản trả bổ sung", "Khoản tiền được lưu riêng và liên kết với phiếu đã trả.",
                    [("Số tiền (đ)", ""), ("Lý do", "")],
                    v => WholeMoney(v[0]) && !string.IsNullOrWhiteSpace(v[1]) ? null : "Nhập số tiền nguyên dương và lý do.");
                if (values is null) return null;
                var payload = (header.DriverId, _month, Parse(values[0]), values[1]);
                if (_supplementPayload != payload) { _supplementPayload = payload; _supplementOperation = Guid.NewGuid(); }
                return new AddPayrollSupplement(payload.Item3, payload.Item4, _supplementOperation);
            }
            default:
                return null;
        }
    }

    private SavePayrollAttendance? ReadAttendance(PayrollAttendanceRow row)
    {
        var window = CreateAttendanceDialog(row);
        window.Owner = Window.GetWindow(this);
        if (window.ShowDialog() != true) return null;

        var values = window.Values;
        return new(row.EntryId, row.WorkDate, row.ScheduleVersion, row.Version,
            ReadTime(values[0]), ReadTime(values[1]), ReadTime(values[2]), ReadTime(values[3]), values[4]);
    }

    internal static PayrollInputWindow CreateAttendanceDialog(PayrollAttendanceRow row)
    {
        var defaultFull = !row.Confirmed && row.Kind == "Shift";
        var window = new PayrollInputWindow("Xác nhận công",
            $"Mục lịch {DisplayTime(row.From)} – {DisplayTime(row.To)} · giờ Việt Nam. "
            + "Chọn ngày trên lịch, sau đó chọn giờ và phút. Bấm × để xóa một mốc. "
            + "Nghỉ hưởng lương cả ca thì chỉ điền hai mốc giờ nghỉ. Nghỉ không lương cả ca thì xóa cả bốn mốc.",
            [], values => ValidateAttendanceInput(row, values));

        var start = row.From.ToOffset(Vietnam).Date;
        var end = row.To.ToOffset(Vietnam).Date;
        window.AddDateTimeField("Bắt đầu làm", Format(row.WorkStart ?? (defaultFull ? row.From : null)), start, end);
        window.AddDateTimeField("Kết thúc làm", Format(row.WorkEnd ?? (defaultFull ? row.To : null)), start, end);
        window.AddDateTimeField("Bắt đầu nghỉ hưởng lương", Format(row.PaidLeaveStart), start, end);
        window.AddDateTimeField("Kết thúc nghỉ hưởng lương", Format(row.PaidLeaveEnd), start, end);
        window.AddTextField("Lý do điều chỉnh", row.Reason ?? "");
        return window;
    }

    internal static string? ValidateAttendanceInput(PayrollAttendanceRow row, string[] values)
    {
        if (values.Take(4).Any(value => !string.IsNullOrWhiteSpace(value) && !TryTime(value, out _)))
            return "Chọn đủ ngày, giờ và phút cho mốc đã nhập.";

        var workStart = ReadTime(values[0]);
        var workEnd = ReadTime(values[1]);
        var leaveStart = ReadTime(values[2]);
        var leaveEnd = ReadTime(values[3]);

        if (workStart.HasValue != workEnd.HasValue)
            return "Nhập đủ giờ bắt đầu và kết thúc làm, hoặc để trống cả hai.";
        if (leaveStart.HasValue != leaveEnd.HasValue)
            return "Nhập đủ giờ bắt đầu và kết thúc nghỉ hưởng lương, hoặc để trống cả hai.";
        if (workStart.HasValue && row.Kind != "Shift")
            return "Chỉ nhập giờ làm cho mục lịch là ca làm việc.";
        if (InvalidInterval(workStart, workEnd) || InvalidInterval(leaveStart, leaveEnd))
            return "Khoảng giờ phải nằm trong mục lịch, kết thúc sau bắt đầu và tối đa 8 giờ.";
        if (workStart < leaveEnd && leaveStart < workEnd)
            return "Giờ làm và giờ nghỉ hưởng lương bị trùng.";

        var changed = workStart != row.From || workEnd != row.To || leaveStart.HasValue;
        return changed && string.IsNullOrWhiteSpace(values[4]) ? "Nhập lý do khi xác nhận nghỉ hoặc đổi giờ làm." : null;

        bool InvalidInterval(DateTimeOffset? start, DateTimeOffset? end) =>
            start.HasValue && (start < row.From || end > row.To || end <= start || end - start > TimeSpan.FromHours(8));
    }

    private string[]? Ask(string title, string hint, (string Label, string Value)[] fields, Func<string[], string?> validate)
    {
        var window = new PayrollInputWindow(title, hint, fields, validate) { Owner = Window.GetWindow(this) };
        return window.ShowDialog() == true ? window.Values : null;
    }

    private bool Confirm(string message) => MessageBox.Show(Window.GetWindow(this), message, "Bảng lương",
        MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private async Task RunAsync(Func<Task<string>> operation)
    {
        if (_busy) return;
        _busy = true;
        UpdateActions();
        StatusText.Text = "Đang xử lý…";
        try { StatusText.Text = await operation(); }
        catch (Exception ex) when (ex is AuthenticationApiException or HttpRequestException or JsonException or OperationCanceledException)
        {
            if (ex is AuthenticationApiException { StatusCode: System.Net.HttpStatusCode.Conflict }) ShowDetail(null);
            StatusText.Text = $"Không thể hoàn tất. {ex.Message}";
        }
        finally { _busy = false; UpdateActions(); }
    }

    private static string DisplayTime(DateTimeOffset value) => value.ToOffset(Vietnam).ToString("dd/MM HH:mm", Vi);
    private static string Format(DateTimeOffset? value) => value?.ToOffset(Vietnam).ToString(ClockText, CultureInfo.InvariantCulture) ?? "";
    private static bool TryTime(string input, out DateTime t) =>
        DateTime.TryParseExact(input, ClockText, CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
    private static DateTimeOffset? ReadTime(string input) => TryTime(input, out var t) ? new(t, Vietnam) : null;
    private static bool Number(string s, out decimal value) => decimal.TryParse(s, NumberStyles.AllowDecimalPoint, Vi, out value)
        || decimal.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    private static decimal Parse(string s) => Number(s, out var value) ? value : 0;
    private static bool WholeMoney(string s) => Number(s, out var value) && value > 0 && decimal.Truncate(value) == value;
}
