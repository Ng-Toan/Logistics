using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Views.Dispatch
{
    public partial class DispatchView : UserControl
    {
        public ObservableCollection<DispatchItem> DispatchItems { get; } = new();

        private readonly DriverCandidate[] _drivers =
        {
            new("DRV01", "Nguyễn Văn Nam", 1500, "08:00 - 17:00", true),
            new("DRV02", "Trần Minh Khoa", 2500, "07:00 - 16:00", true),
            new("DRV05", "Võ Hoàng Phúc", 3500, "10:00 - 19:00", true)
        };

        public DispatchView()
        {
            InitializeComponent();
            DataContext = this;

            DispatchItems.Add(new DispatchItem("REQ-010", "Công ty An Phát", 850, "14:00 - 15:30"));
            DispatchItems.Add(new DispatchItem("REQ-011", "Minh Thành", 1800, "15:00 - 16:00"));
            DispatchItems.Add(new DispatchItem("REQ-012", "Tân Khang", 3200, "17:00 - 18:30"));
        }

        private void FindDriver_Click(object sender, RoutedEventArgs e)
        {
            if (DispatchGrid.SelectedItem is not DispatchItem item)
            {
                MessageBox.Show("Hãy chọn một yêu cầu trước.", "Điều phối");
                return;
            }

            var candidate = _drivers
                .Where(d => d.Available && d.CapacityKg >= item.Weight)
                .OrderBy(d => d.CapacityKg)
                .FirstOrDefault();

            if (candidate == null)
            {
                item.SuggestedDriver = "Không có";
                SuggestionText.Text = "Không tìm thấy Driver đủ tải trọng và đang sẵn sàng.";
            }
            else
            {
                item.SuggestedDriver = $"{candidate.Code} - {candidate.Name}";
                SuggestionText.Text = $"Gợi ý: {candidate.Name} • tải {candidate.CapacityKg:N0} kg • ca {candidate.Shift}";
            }

            DispatchGrid.Items.Refresh();
        }

        private void Assign_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as FrameworkElement)?.Tag as DispatchItem;
            if (item == null) return;

            if (string.IsNullOrWhiteSpace(item.SuggestedDriver) || item.SuggestedDriver == "Không có")
            {
                MessageBox.Show("Hãy tìm Driver phù hợp trước khi phân công.", "Điều phối");
                return;
            }

            item.Status = "Chờ Driver xác nhận";
            DispatchGrid.Items.Refresh();
            MessageBox.Show($"Đã gửi phân công {item.RequestCode} cho {item.SuggestedDriver}.\nDriver sẽ có thời gian phản hồi; timeout được xem là từ chối.", "Điều phối");
        }

        public class DispatchItem
        {
            public DispatchItem(string requestCode, string customer, double weight, string deliveryWindow)
            {
                RequestCode = requestCode;
                Customer = customer;
                Weight = weight;
                DeliveryWindow = deliveryWindow;
                SuggestedDriver = "";
                Status = "Sẵn sàng điều phối";
            }

            public string RequestCode { get; set; }
            public string Customer { get; set; }
            public double Weight { get; set; }
            public string DeliveryWindow { get; set; }
            public string SuggestedDriver { get; set; }
            public string Status { get; set; }
        }

        private record DriverCandidate(string Code, string Name, double CapacityKg, string Shift, bool Available);
    }
}