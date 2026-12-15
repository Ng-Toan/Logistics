using System.Windows;
using System.Windows.Controls;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Schedules;

namespace Logistics.Admin.Wpf.Views.Schedules;

internal sealed class HolidayDayOffDialog : Window
{
    private sealed record DriverOption(DriverListItemResponse Driver)
    {
        public string Label => $"{Driver.DriverCode} · {Driver.FullName}{(Driver.AccountStatus == "LOCKED" ? " · Đã khóa" : "")}";
        public override string ToString() => Label;
    }

    private readonly CheckBox _allDrivers = new() { Content = "Tất cả tài xế chưa nghỉ việc" };
    private readonly ComboBox _driver = new();
    private readonly DatePicker _startDate = new();
    private readonly DatePicker _endDate = new();
    private readonly TextBox _holidayName = new() { MaxLength = 500 };
    private readonly TextBlock _error;

    public CreateScheduleDayOffRequest? Result { get; private set; }

    public HolidayDayOffDialog(IReadOnlyList<DriverListItemResponse> drivers, DateOnly selectedWeek)
    {
        Title = "Thêm ngày nghỉ lễ";
        var fields = new StackPanel();
        _error = ScheduleDialogLayout.Build(this,Title,"Ngày nghỉ tính trọn ngày. Kỳ nghỉ qua nhiều tuần sẽ tự chia vào lịch của từng tuần.",fields,Save_Click);
        fields.Children.Add(_allDrivers);
        ScheduleDialogLayout.Name(this,"AllDriversBox",_allDrivers);
        _allDrivers.Checked += (_, _) => _driver.IsEnabled = false;
        _allDrivers.Unchecked += (_, _) => _driver.IsEnabled = true;
        foreach (var driver in drivers.Where(x => x.EmploymentStatus != "TERMINATED").OrderByDescending(x => x.Id))
            _driver.Items.Add(new DriverOption(driver));
        _driver.SelectedIndex = _driver.Items.Count > 0 ? 0 : -1;
        AddField(fields, "Tài xế (khi không chọn tất cả)", _driver);

        var tomorrow = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).DateTime).AddDays(1);
        var initial = selectedWeek > tomorrow ? selectedWeek : tomorrow;
        _startDate.SelectedDate = initial.ToDateTime(TimeOnly.MinValue);
        _endDate.SelectedDate = initial.ToDateTime(TimeOnly.MinValue);
        AddField(fields, "Từ ngày", _startDate);
        AddField(fields, "Đến hết ngày", _endDate);
        AddField(fields, "Tên ngày lễ / lý do nghỉ *", _holidayName);
        _holidayName.TextChanged += (_,_) => ScheduleDialogLayout.Error(_error,ScheduleTextValidation.HolidayNameError(_holidayName.Text));
        fields.Children.Add(new TextBlock
        {
            Text = "Mọi tuần trong khoảng chọn phải có lịch. Nếu có ca hoặc chuyến trùng, hệ thống sẽ không lưu ngày nghỉ nào.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = System.Windows.Media.Brushes.DimGray,
            Margin = new Thickness(0, 12, 0, 0)
        });
    }

    private void AddField(Panel parent, string label, Control control)
    {
        var name = ReferenceEquals(control,_driver) ? "HolidayDriverBox" : ReferenceEquals(control,_startDate) ? "StartDateBox"
            : ReferenceEquals(control,_endDate) ? "EndDateBox" : "HolidayNameBox";
        ScheduleDialogLayout.Field(this,parent,label,name,control);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (ScheduleTextValidation.HolidayNameError(_holidayName.Text) is {} nameError)
        {
            ScheduleDialogLayout.Error(_error,nameError);
            return;
        }
        if (_startDate.SelectedDate is not DateTime start || _endDate.SelectedDate is not DateTime end
            || end.Date < start.Date || end.Year == 9999)
        {
            ScheduleDialogLayout.Error(_error,"Ngày kết thúc phải bằng hoặc sau ngày bắt đầu.");
            return;
        }
        if ((end.Date - start.Date).Days >= 31)
        {
            ScheduleDialogLayout.Error(_error,"Một lần thêm ngày nghỉ lễ chỉ được chọn tối đa 31 ngày.");
            return;
        }
        var all = _allDrivers.IsChecked == true;
        if (!all && _driver.SelectedItem is not DriverOption)
        {
            ScheduleDialogLayout.Error(_error,"Hãy chọn một tài xế hoặc chọn tất cả tài xế chưa nghỉ việc.");
            return;
        }
        if (new DateTimeOffset(start.Date, TimeSpan.FromHours(7)) <= DateTimeOffset.UtcNow)
        {
            ScheduleDialogLayout.Error(_error,"Chỉ được thêm ngày nghỉ chưa bắt đầu.");
            return;
        }
        var name = _holidayName.Text.Trim();
        Result = new CreateScheduleDayOffRequest(
            DateOnly.FromDateTime(start), DateOnly.FromDateTime(end),
            all ? null : (_driver.SelectedItem as DriverOption)!.Driver.Id,
            all, name, name);
        DialogResult = true;
    }
}
