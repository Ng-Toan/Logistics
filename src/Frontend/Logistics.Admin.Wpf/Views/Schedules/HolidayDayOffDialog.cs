using System.Windows;
using System.Windows.Controls;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Schedules;

namespace Logistics.Admin.Wpf.Views.Schedules;

internal sealed class HolidayDayOffDialog : Window
{
    private sealed record DriverOption(DriverListItemResponse Driver)
    {
        public override string ToString() => $"{Driver.DriverCode} · {Driver.FullName}";
    }

    private readonly CheckBox _allDrivers = new() { Content = "Tất cả tài xế chưa nghỉ việc" };
    private readonly ComboBox _driver = new();
    private readonly DatePicker _startDate = new();
    private readonly DatePicker _endDate = new();
    private readonly TextBox _holidayName = new() { MaxLength = 500 };

    public CreateScheduleDayOffRequest? Result { get; private set; }

    public HolidayDayOffDialog(IReadOnlyList<DriverListItemResponse> drivers, DateOnly selectedWeek)
    {
        Title = "Thêm ngày nghỉ lễ";
        Width = 500;
        Height = 440;
        MinWidth = 440;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = System.Windows.Media.Brushes.White;

        var root = new DockPanel { Margin = new Thickness(22) };
        Content = root;
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        var cancel = new Button { Content = "Hủy", Width = 90, Margin = new Thickness(0, 12, 8, 0), Padding = new Thickness(8) };
        cancel.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(cancel);
        var save = new Button { Content = "Lưu", Width = 90, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(8) };
        save.Click += Save_Click;
        buttons.Children.Add(save);

        var fields = new StackPanel();
        root.Children.Add(fields);
        fields.Children.Add(new TextBlock
        {
            Text = "Ngày nghỉ tính trọn ngày. Kỳ nghỉ qua nhiều tuần sẽ tự chia vào lịch của từng tuần.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        fields.Children.Add(_allDrivers);
        _allDrivers.Checked += (_, _) => _driver.IsEnabled = false;
        _allDrivers.Unchecked += (_, _) => _driver.IsEnabled = true;
        foreach (var driver in drivers.Where(x => x.EmploymentStatus != "TERMINATED").OrderBy(x => x.FullName))
            _driver.Items.Add(new DriverOption(driver));
        _driver.SelectedIndex = _driver.Items.Count > 0 ? 0 : -1;
        AddField(fields, "Tài xế (khi không chọn tất cả)", _driver);

        var tomorrow = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).DateTime).AddDays(1);
        var initial = selectedWeek > tomorrow ? selectedWeek : tomorrow;
        _startDate.SelectedDate = initial.ToDateTime(TimeOnly.MinValue);
        _endDate.SelectedDate = initial.ToDateTime(TimeOnly.MinValue);
        AddField(fields, "Từ ngày", _startDate);
        AddField(fields, "Đến hết ngày", _endDate);
        AddField(fields, "Tên ngày lễ / lý do nghỉ", _holidayName);
        fields.Children.Add(new TextBlock
        {
            Text = "Mọi tuần trong khoảng chọn phải có lịch. Nếu có ca hoặc chuyến trùng, hệ thống sẽ không lưu ngày nghỉ nào.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = System.Windows.Media.Brushes.DimGray,
            Margin = new Thickness(0, 12, 0, 0)
        });
    }

    private static void AddField(Panel parent, string label, Control control)
    {
        parent.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 4) });
        control.MinHeight = 30;
        parent.Children.Add(control);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_startDate.SelectedDate is not DateTime start || _endDate.SelectedDate is not DateTime end
            || end.Date < start.Date || end.Year == 9999)
        {
            MessageBox.Show(this, "Ngày kết thúc phải bằng hoặc sau ngày bắt đầu.", "Khoảng ngày chưa đúng",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if ((end.Date - start.Date).Days >= 31)
        {
            MessageBox.Show(this, "Một lần thêm ngày nghỉ lễ chỉ được chọn tối đa 31 ngày.", "Khoảng ngày quá dài",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var all = _allDrivers.IsChecked == true;
        if (!all && _driver.SelectedItem is not DriverOption)
        {
            MessageBox.Show(this, "Hãy chọn một tài xế hoặc chọn tất cả tài xế chưa nghỉ việc.", "Chưa chọn tài xế",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (new DateTimeOffset(start.Date, TimeSpan.FromHours(7)) <= DateTimeOffset.UtcNow)
        {
            MessageBox.Show(this, "Chỉ được thêm ngày nghỉ chưa bắt đầu.", "Ngày nghỉ đã bắt đầu",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var name = _holidayName.Text.Trim();
        if (name.Length is < 1 or > 500)
        {
            MessageBox.Show(this, "Hãy nhập tên ngày lễ, tối đa 500 ký tự.", "Tên ngày lễ chưa đúng",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Result = new CreateScheduleDayOffRequest(
            DateOnly.FromDateTime(start), DateOnly.FromDateTime(end),
            all ? null : (_driver.SelectedItem as DriverOption)!.Driver.Id,
            all, name, name);
        DialogResult = true;
    }
}
