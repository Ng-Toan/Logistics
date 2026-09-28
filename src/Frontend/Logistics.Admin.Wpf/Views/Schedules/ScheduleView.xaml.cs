using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Schedules
{
    public partial class ScheduleView : UserControl
    {
        public ObservableCollection<ScheduleItem> ScheduleItems { get; } = new();
        private ICollectionView _view;

        public ScheduleView()
        {
            InitializeComponent();
            DataContext = this;

            ScheduleItems.Add(new ScheduleItem("DRV01 - Nguyễn Văn Nam", "Thứ 2", "08:00", "17:00", "Đang làm"));
            ScheduleItems.Add(new ScheduleItem("DRV02 - Trần Minh Khoa", "Thứ 2", "07:00", "16:00", "Đang làm"));
            ScheduleItems.Add(new ScheduleItem("DRV03 - Lê Quốc Bảo", "Thứ 2", "09:00", "15:00", "Đang làm"));
            ScheduleItems.Add(new ScheduleItem("DRV05 - Võ Hoàng Phúc", "Thứ 3", "10:00", "19:00", "Đang làm"));

            _view = CollectionViewSource.GetDefaultView(ScheduleItems);
            _view.Filter = FilterItem;
        }

        private bool FilterItem(object obj)
        {
            if (obj is not ScheduleItem item) return false;

            var keyword = (SearchBox?.Text ?? "").Trim().ToLowerInvariant();
            var day = (DayFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString()
                      ?? "Tất cả ngày";

            var matchKeyword =
                string.IsNullOrWhiteSpace(keyword)
                || item.Driver.ToLowerInvariant().Contains(keyword);

            var matchDay =
                day == "Tất cả ngày" || item.Day == day;

            return matchKeyword && matchDay;
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
            => _view?.Refresh();

        private void DayFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
            => _view?.Refresh();

        private void AddSchedule_Click(object sender, RoutedEventArgs e)
        {
            DriverBox.Text = "";
            DayBox.SelectedIndex = 0;
            StartBox.Text = "08:00";
            EndBox.Text = "17:00";
            EditPanel.Visibility = Visibility.Visible;
        }

        private void SaveSchedule_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(DriverBox.Text)
                || !TimeSpan.TryParse(StartBox.Text, out var start)
                || !TimeSpan.TryParse(EndBox.Text, out var end)
                || end <= start)
            {
                MessageBox.Show(
                    "Vui lòng nhập Driver và giờ bắt đầu/kết thúc hợp lệ.",
                    "Lịch làm việc");
                return;
            }

            var day =
                (DayBox.SelectedItem as ComboBoxItem)?.Content?.ToString()
                ?? "Thứ 2";

            ScheduleItems.Add(
                new ScheduleItem(
                    DriverBox.Text.Trim(),
                    day,
                    start.ToString(@"hh\:mm"),
                    end.ToString(@"hh\:mm"),
                    "Đang làm"));

            EditPanel.Visibility = Visibility.Collapsed;
        }

        private void CancelSchedule_Click(object sender, RoutedEventArgs e)
            => EditPanel.Visibility = Visibility.Collapsed;

        private void CheckTripTime_Click(object sender, RoutedEventArgs e)
        {
            var item =
                (sender as FrameworkElement)?.Tag as ScheduleItem;

            if (item == null) return;

            var tripStart = TimeSpan.Parse("15:00");
            var tripEnd = TimeSpan.Parse("16:00");

            var workStart = TimeSpan.Parse(item.Start);
            var workEnd = TimeSpan.Parse(item.End);

            var valid =
                tripStart >= workStart && tripEnd <= workEnd;

            MessageBox.Show(
                valid
                    ? $"{item.Driver} phù hợp chuyến 15:00 - 16:00."
                    : $"{item.Driver} KHÔNG phù hợp chuyến 15:00 - 16:00 vì lịch làm việc là {item.Start} - {item.End}.",
                "Kiểm tra lịch");
        }

        private void DeleteSchedule_Click(object sender, RoutedEventArgs e)
        {
            var item =
                (sender as FrameworkElement)?.Tag as ScheduleItem;

            if (item == null) return;

            if (MessageBox.Show(
                    $"Xóa lịch của {item.Driver}?",
                    "Xác nhận",
                    MessageBoxButton.YesNo)
                == MessageBoxResult.Yes)
            {
                ScheduleItems.Remove(item);
            }
        }

        public class ScheduleItem
        {
            public ScheduleItem(
                string driver,
                string day,
                string start,
                string end,
                string status)
            {
                Driver = driver;
                Day = day;
                Start = start;
                End = end;
                Status = status;
            }

            public string Driver { get; set; }
            public string Day { get; set; }
            public string Start { get; set; }
            public string End { get; set; }
            public string Status { get; set; }
        }
    }
}