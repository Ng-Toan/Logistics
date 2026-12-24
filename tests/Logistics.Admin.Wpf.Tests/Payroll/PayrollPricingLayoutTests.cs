using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Views.Payroll;
using Logistics.Admin.Wpf.Views.Pricing;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.Payroll;

namespace Logistics.Admin.Wpf.Tests;

public sealed class PayrollPricingLayoutTests
{
    [Fact]
    public void SharedWheelBehaviorForwardsOnlyWhenTheNestedViewerReachesAnEdge() =>
        TripPlanningWorkflowTests.Sta(() =>
        {
            var inner = new ScrollViewer { Height = 100, Content = new Border { Height = 300 } };
            var content = new StackPanel();
            content.Children.Add(inner);
            content.Children.Add(new Border { Height = 400 });
            var page = new ScrollViewer { Content = content };
            NestedScrollBehavior.SetForwardWheel(inner, true);
            Layout(page, 400, 200);

            Wheel(inner, -120, page);
            Assert.True(inner.VerticalOffset > 0);
            Assert.Equal(0, page.VerticalOffset);

            inner.ScrollToBottom();
            Refresh(page);
            var innerBottom = inner.VerticalOffset;
            Wheel(inner, -120, page);
            Assert.Equal(innerBottom, inner.VerticalOffset);
            Assert.True(page.VerticalOffset > 0);

            NestedScrollBehavior.SetForwardWheel(inner, false);
            var pageOffset = page.VerticalOffset;
            Wheel(inner, -120, page);
            Assert.Equal(pageOffset, page.VerticalOffset);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(1050, 410)]
    [InlineData(600, 350)]
    public void CompactPayrollKeepsAttendanceRowsReachableWithTheWheel(int width, int height) =>
        TripPlanningWorkflowTests.Sta(() =>
        {
            var view = new PayrollView();
            var grid = Assert.IsType<DataGrid>(view.FindName("AttendanceGrid"));
            grid.ItemsSource = Attendances(4);
            var summary = Assert.IsType<TextBlock>(view.FindName("DetailSummary"));
            summary.Text = "Lương tháng 8.800.000đ · 176 giờ chuẩn · 0 giờ làm · 0 giờ nghỉ có lương · 0 giờ đêm · Thiếu xác nhận từ 02/11/2026.";
            var status = Assert.IsType<TextBlock>(view.FindName("StatusText"));
            status.Text = "Đã xác nhận ngày 03/11/2026 · Nghỉ không lương.";
            Layout(view, width, height);
            var search = Assert.IsType<FluentSearchBox>(view.FindName("Search"));
            Assert.Equal("Tìm theo tên hoặc mã tài xế", search.PlaceholderText);
            Assert.True(search.ClearButtonEnabled);
            var tabs = Assert.IsType<TabControl>(view.FindName("PayrollTabs"));
            Assert.Same(view.FindResource("WorkspaceTabControl"), tabs.Style);
            var draft = Assert.IsType<Button>(view.FindName("DraftButton"));
            Assert.Equal("draft", draft.CommandParameter);
            Assert.Same(view.FindResource("WorkspacePrimaryButton"), draft.Style);
            var statusBeforeScroll = status.TransformToAncestor(view).TransformBounds(new Rect(status.RenderSize));

            var page = Assert.IsType<ScrollViewer>(view.FindName("PageScroll"));
            var inner = GridScroll(grid);
            Assert.True(page.ScrollableHeight > 0);
            Assert.Equal(0, inner.ScrollableHeight);
            Assert.Equal(TextWrapping.Wrap, summary.TextWrapping);
            Assert.True(grid.ActualHeight >= 180);

            while (page.VerticalOffset < page.ScrollableHeight)
            {
                var before = page.VerticalOffset;
                Wheel(inner, -120, view);
                Assert.True(page.VerticalOffset > before);
            }

            var last = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(3));
            var bounds = last.TransformToAncestor(view).TransformBounds(new Rect(last.RenderSize));
            Assert.InRange(bounds.Top, 0, height);
            Assert.InRange(bounds.Bottom, 0, height);
            var statusAfterScroll = status.TransformToAncestor(view).TransformBounds(new Rect(status.RenderSize));
            Assert.Equal(statusBeforeScroll, statusAfterScroll);
            Assert.InRange(statusAfterScroll.Top, bounds.Bottom, height);
            Assert.InRange(statusAfterScroll.Bottom, 0, height);
            var bottom = page.VerticalOffset;
            Wheel(inner, 120, view);
            Assert.True(page.VerticalOffset < bottom);
            return Task.CompletedTask;
        });

    [Fact]
    public void WheelUsesAttendanceTableUntilItReachesTheLastRow() =>
        TripPlanningWorkflowTests.Sta(() =>
        {
            var view = new PayrollView();
            var grid = Assert.IsType<DataGrid>(view.FindName("AttendanceGrid"));
            grid.ItemsSource = Attendances(24);
            Layout(view, 650, 400);

            var page = Assert.IsType<ScrollViewer>(view.FindName("PageScroll"));
            var inner = GridScroll(grid);
            Assert.True(inner.ScrollableHeight > 0);
            var pageOffset = page.VerticalOffset;
            Wheel(inner, -120, view);
            Assert.True(inner.VerticalOffset > 0);
            Assert.Equal(pageOffset, page.VerticalOffset);

            inner.ScrollToBottom();
            Refresh(view);
            Assert.Equal(inner.ScrollableHeight, inner.VerticalOffset);
            Wheel(inner, -120, view);
            Assert.True(page.VerticalOffset > pageOffset);
            return Task.CompletedTask;
        });

    [Fact]
    public void ExtraStopHeaderMatchesTheRightAlignedFeeCells() =>
        TripPlanningWorkflowTests.Sta(() =>
        {
            var view = new PricingView();
            var grid = Assert.IsType<DataGrid>(view.FindName("TariffGrid"));
            var row = new { VehicleName = "Van tải nhỏ", ExtraStopVnd = 30_000m, LocalEffective = DateTimeOffset.Now };
            grid.ItemsSource = new[] { row };
            Layout(view, 900, 450);

            var column = grid.Columns.Single(c => Equals(c.Header, "Phí dừng thêm"));
            var header = Descendants<DataGridColumnHeader>(grid).Single(h => h.Column == column);
            var text = Assert.IsType<TextBlock>(column.GetCellContent(row));
            Assert.Equal(HorizontalAlignment.Right, header.HorizontalContentAlignment);
            Assert.Equal(TextAlignment.Right, text.TextAlignment);
            Assert.Equal(text.Margin.Right, header.Padding.Right);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("", "", "Nghỉ không lương")]
    [InlineData("2026-11-03 06:00", "2026-11-03 14:00", "Nghỉ hưởng lương 8 giờ")]
    public void FullShiftLeaveRequiresAReasonAndHasAnExplicitConfirmation(string start, string end, string label)
    {
        var row = MorningShift();
        string[] values = ["", "", start, end, ""];
        Assert.Equal("Nhập lý do khi xác nhận nghỉ hoặc đổi giờ làm.", PayrollView.ValidateAttendanceInput(row, values));
        values[4] = "Nghỉ đã duyệt";
        Assert.Null(PayrollView.ValidateAttendanceInput(row, values));

        var saved = row with { Confirmed = true, PaidLeaveStart = start.Length > 0 ? row.From : null,
            PaidLeaveEnd = end.Length > 0 ? row.To : null };
        Assert.Equal(label, PayrollView.DescribeAttendance(saved));
        Assert.Equal("Chưa xác nhận", PayrollView.DescribeAttendance(row));
    }

    [Theory]
    [InlineData("2026-11-03 06:00", "", "", "", "Nhập đủ giờ bắt đầu và kết thúc làm")]
    [InlineData("", "", "2026-11-03 06:00", "", "Nhập đủ giờ bắt đầu và kết thúc nghỉ hưởng lương")]
    [InlineData("", "", "2026-11-03 05:00", "2026-11-03 14:00", "Khoảng giờ phải nằm trong mục lịch")]
    [InlineData("2026-11-03 06:00", "2026-11-03 10:00", "2026-11-03 09:00", "2026-11-03 14:00", "Giờ làm và giờ nghỉ hưởng lương bị trùng")]
    [InlineData("2026-11-03 06:00", "2026-11-03 14:00", "", "", null)]
    public void AttendanceFormChecksIncompleteOrOverlappingTimesBeforeClose(
        string workStart, string workEnd, string leaveStart, string leaveEnd, string? expectedError)
    {
        var error = PayrollView.ValidateAttendanceInput(MorningShift(), [workStart, workEnd, leaveStart, leaveEnd, ""]);
        if (expectedError is null) Assert.Null(error);
        else Assert.StartsWith(expectedError, error);
    }

    [Fact]
    public void AttendanceDialogUsesCalendarPickersForBothDatesOfAHistoricalNightShift() =>
        TripPlanningWorkflowTests.Sta(() =>
        {
            var start = new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.FromHours(7));
            var row = MorningShift() with { From = start, To = start.AddHours(8), Shift = "Night" };
            var dialog = PayrollView.CreateAttendanceDialog(row);
            var content = Assert.IsType<DockPanel>(dialog.Content);
            Layout(content, 570, 620);

            var fields = Assert.IsType<StackPanel>(dialog.FindName("Fields"));
            var pickers = fields.Children.OfType<RequestDateTimePicker>().ToArray();
            Assert.Equal(4, pickers.Length);
            Assert.Single(fields.Children.OfType<TextBox>());
            Assert.Equal("2026-11-30 22:00", pickers[0].Text);
            Assert.Equal("2026-12-01 06:00", pickers[1].Text);
            Assert.Empty(pickers[2].Text);

            foreach (var picker in pickers)
            {
                picker.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                var calendar = Assert.IsType<DatePicker>(picker.FindName("DatePart"));
                Assert.Equal(start.Date, calendar.DisplayDateStart);
                Assert.Equal(start.AddDays(1).Date, calendar.DisplayDateEnd);
                Assert.False(calendar.BlackoutDates.Contains(start.Date));
                var dateText = Assert.IsType<DatePickerTextBox>(calendar.Template.FindName("PART_TextBox", calendar));
                Assert.True(dateText.IsReadOnly);
            }
            return Task.CompletedTask;
        });

    [Fact]
    public void AttendanceDialogCanClearWorkAndSelectPaidLeaveWithoutTyping() =>
        TripPlanningWorkflowTests.Sta(() =>
        {
            var row = MorningShift();
            var dialog = PayrollView.CreateAttendanceDialog(row);
            var content = Assert.IsType<DockPanel>(dialog.Content);
            Layout(content, 570, 620);

            var fields = Assert.IsType<StackPanel>(dialog.FindName("Fields"));
            var pickers = fields.Children.OfType<RequestDateTimePicker>().ToArray();
            foreach (var picker in pickers.Take(2))
            {
                var clear = Assert.IsType<Button>(picker.FindName("ClearTimeButton"));
                clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Empty(picker.Text);
            }

            var startCalendar = Assert.IsType<DatePicker>(pickers[2].FindName("DatePart"));
            Assert.Null(startCalendar.SelectedDate);
            startCalendar.SelectedDate = row.From.Date;
            var confirm = Descendants<Button>(content).Single(button => button.IsDefault);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Chọn đủ ngày, giờ và phút cho mốc đã nhập.", Assert.IsType<TextBlock>(dialog.FindName("Error")).Text);

            SelectTime(pickers[2], row.From.Date, "06", "00");
            SelectTime(pickers[3], row.To.Date, "13", "59");
            var selected = pickers.Select(picker => picker.Text).Append("Nghỉ đã duyệt").ToArray();
            Assert.Equal("2026-11-03 06:00", selected[2]);
            Assert.Equal("2026-11-03 13:59", selected[3]);
            Assert.Null(PayrollView.ValidateAttendanceInput(row, selected));
            return Task.CompletedTask;
        });

    private static void SelectTime(RequestDateTimePicker picker, DateTime date, string hour, string minute)
    {
        Assert.IsType<DatePicker>(picker.FindName("DatePart")).SelectedDate = date;
        Assert.IsType<ComboBox>(picker.FindName("HourPart")).SelectedItem = hour;
        Assert.IsType<ComboBox>(picker.FindName("MinutePart")).SelectedItem = minute;
    }

    private static PayrollAttendanceRow MorningShift()
    {
        var start = new DateTimeOffset(2026, 11, 3, 6, 0, 0, TimeSpan.FromHours(7));
        return new(1, 0, null, new DateOnly(2026, 11, 3), new DateOnly(2026, 11, 2),
            "Shift", "Morning", start, start.AddHours(8), false, null, null, null, null, null, true);
    }

    private static object[] Attendances(int count) => Enumerable.Range(0, count).Select(i => (object)new
    {
        Schedule = $"Ca sáng · {i + 1:00}/11 06:00 – {i + 1:00}/11 14:00",
        Confirmation = "Chưa xác nhận",
        Row = new { WeekStart = new DateOnly(2026, 11, 2), Reason = "" }
    }).ToArray();

    private static ScrollViewer GridScroll(DataGrid table) =>
        Assert.IsType<ScrollViewer>(table.Template.FindName("DG_ScrollViewer", table));

    private static void Wheel(ScrollViewer inner, int delta, FrameworkElement view)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
        {
            RoutedEvent = Mouse.PreviewMouseWheelEvent
        };
        inner.RaiseEvent(args);
        if (!args.Handled)
        {
            args.RoutedEvent = Mouse.MouseWheelEvent;
            inner.RaiseEvent(args);
        }
        Refresh(view);
    }

    private static void Layout(FrameworkElement view, int width, int height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        Refresh(view);
    }

    private static void Refresh(FrameworkElement view)
    {
        view.UpdateLayout();
        view.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        view.UpdateLayout();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
