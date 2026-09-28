using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.ComponentModel;

namespace Logistics.Admin.Wpf.Views.Incidents
{
    public partial class IncidentView : UserControl
    {
        public ObservableCollection<IncidentItem> IncidentItems { get; } = new();
        private ICollectionView? _view;

        public IncidentView()
        {
            InitializeComponent();
            DataContext = this;

            IncidentItems.Add(new IncidentItem("SC001", "TRIP-021", "Nguyễn Văn Nam", "Kẹt xe", "Ùn tắc tại nút giao, ETA tăng 25 phút"));
            IncidentItems.Add(new IncidentItem("SC002", "TRIP-022", "Trần Minh Khoa", "Xe hỏng", "Xe không thể tiếp tục hành trình"));
            IncidentItems.Add(new IncidentItem("SC003", "TRIP-023", "Võ Hoàng Phúc", "Giao thất bại", "Khách chưa thể nhận hàng"));

            _view = CollectionViewSource.GetDefaultView(IncidentItems);
            _view.Filter = FilterItem;
        }

        private bool FilterItem(object obj)
        {
            if (obj is not IncidentItem item) return false;
            var key = (SearchBox?.Text ?? "").Trim().ToLowerInvariant();
            var type = (TypeFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Tất cả loại";

            var match = string.IsNullOrWhiteSpace(key)
                        || item.Code.ToLowerInvariant().Contains(key)
                        || item.TripCode.ToLowerInvariant().Contains(key)
                        || item.Driver.ToLowerInvariant().Contains(key);

            return match && (type == "Tất cả loại" || item.Type == type);
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();
        private void TypeFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => _view?.Refresh();

        private void Process_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as FrameworkElement)?.Tag as IncidentItem;
            if (item == null) return;

            item.Status = "Đang xử lý";
            IncidentGrid.Items.Refresh();

            var message = item.Type switch
            {
                "Xe hỏng" => "Xe hỏng: chuyển sang quy trình tìm Driver thay thế trước khi tiếp tục chuyến.",
                "Giao thất bại" => "Giao thất bại: ghi nhận chờ xử lý. Sau chuyến có thể gom lô thất bại thành yêu cầu mới.",
                "Kẹt xe" => "Kẹt xe: cập nhật ETA/cảnh báo trễ và cân nhắc tính lại tuyến.",
                _ => "Đã ghi nhận xử lý sự cố."
            };

            MessageBox.Show(message, "Xử lý sự cố");
        }

        private void Resolve_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as FrameworkElement)?.Tag as IncidentItem;
            if (item == null) return;

            item.Status = "Đã xử lý";
            IncidentGrid.Items.Refresh();
        }

        public class IncidentItem
        {
            public IncidentItem(string code, string tripCode, string driver, string type, string description)
            {
                Code = code;
                TripCode = tripCode;
                Driver = driver;
                Type = type;
                Description = description;
                Status = "Chờ xử lý";
            }

            public string Code { get; set; }
            public string TripCode { get; set; }
            public string Driver { get; set; }
            public string Type { get; set; }
            public string Description { get; set; }
            public string Status { get; set; }
        }
    }
}