using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Drivers
{
    public partial class DriverView : UserControl
    {
        public ObservableCollection<DriverItem> DriverItems { get; } = new();
        private ICollectionView _view;

        public DriverView()
        {
            InitializeComponent();
            DataContext = this;

            DriverItems.Add(new DriverItem("DRV01", "Nguyễn Văn Nam", "0901000001", "Xe tải 1.5T", "08:00 - 17:00", "Sẵn sàng", "Hoạt động"));
            DriverItems.Add(new DriverItem("DRV02", "Trần Minh Khoa", "0901000002", "Xe tải 2.5T", "07:00 - 16:00", "Đang giao", "Hoạt động"));
            DriverItems.Add(new DriverItem("DRV03", "Lê Quốc Bảo", "0901000003", "Chưa cấp xe", "09:00 - 18:00", "Chưa sẵn sàng", "Hoạt động"));
            DriverItems.Add(new DriverItem("DRV04", "Phạm Tuấn Anh", "0901000004", "Xe tải 1.5T", "08:00 - 17:00", "Chưa sẵn sàng", "Đã khóa"));

            _view = CollectionViewSource.GetDefaultView(DriverItems);
            _view.Filter = FilterItem;
        }

        private bool FilterItem(object obj)
        {
            if (obj is not DriverItem item) return false;
            var key = (SearchBox?.Text ?? "").Trim().ToLowerInvariant();
            var status = (StatusFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Tất cả trạng thái";

            var match = string.IsNullOrWhiteSpace(key)
                        || item.Code.ToLowerInvariant().Contains(key)
                        || item.Name.ToLowerInvariant().Contains(key)
                        || item.Phone.Contains(key);

            return match && (status == "Tất cả trạng thái" || item.Availability == status);
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();
        private void StatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => _view?.Refresh();

        private void ToggleReady_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as FrameworkElement)?.Tag as DriverItem;
            if (item == null) return;

            if (item.AccountStatus == "Đã khóa")
            {
                MessageBox.Show("Tài khoản đang bị khóa.", "Driver");
                return;
            }

            if (item.VehicleType == "Chưa cấp xe")
            {
                MessageBox.Show("Driver chưa được cấp xe nên không thể bật Sẵn sàng.", "Driver");
                return;
            }

            if (item.Availability == "Đang giao")
            {
                MessageBox.Show("Driver đang thực hiện chuyến, không thể đổi trạng thái thủ công.", "Driver");
                return;
            }

            item.Availability = item.Availability == "Sẵn sàng" ? "Chưa sẵn sàng" : "Sẵn sàng";
            DriverGrid.Items.Refresh();
            _view.Refresh();
        }

        private void ToggleLock_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as FrameworkElement)?.Tag as DriverItem;
            if (item == null) return;

            item.AccountStatus = item.AccountStatus == "Đã khóa" ? "Hoạt động" : "Đã khóa";
            if (item.AccountStatus == "Đã khóa" && item.Availability != "Đang giao")
                item.Availability = "Chưa sẵn sàng";

            DriverGrid.Items.Refresh();
        }

        public class DriverItem
        {
            public DriverItem(string code, string name, string phone, string vehicleType, string shift, string availability, string accountStatus)
            {
                Code = code;
                Name = name;
                Phone = phone;
                VehicleType = vehicleType;
                Shift = shift;
                Availability = availability;
                AccountStatus = accountStatus;
            }

            public string Code { get; set; }
            public string Name { get; set; }
            public string Phone { get; set; }
            public string VehicleType { get; set; }
            public string Shift { get; set; }
            public string Availability { get; set; }
            public string AccountStatus { get; set; }
        }
    }
}