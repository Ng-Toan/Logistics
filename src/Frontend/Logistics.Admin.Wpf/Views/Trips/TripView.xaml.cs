using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Trips
{
    public partial class TripView : UserControl
    {
        public ObservableCollection<TripItem> TripItems { get; } = new();
        private ICollectionView? _view;

        public TripView()
        {
            InitializeComponent();
            DataContext = this;

            TripItems.Add(
                new TripItem(
                    "TRIP-021",
                    "REQ004",
                    "DRV01 - Nguyễn Văn Nam",
                    2,
                    3,
                    "Chờ Driver xác nhận"));

            TripItems.Add(
                new TripItem(
                    "TRIP-022",
                    "REQ005",
                    "DRV02 - Trần Minh Khoa",
                    1,
                    2,
                    "Đang lấy hàng"));

            TripItems.Add(
                new TripItem(
                    "TRIP-023",
                    "REQ006",
                    "DRV05 - Võ Hoàng Phúc",
                    3,
                    1,
                    "Đã lấy hết hàng"));
        }

        private bool FilterItem(object obj)
        {
            if (obj is not TripItem item) return false;

            var keyword = (SearchBox?.Text ?? "").Trim().ToLowerInvariant();
            var status = (StatusFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString()
                         ?? "Tất cả trạng thái";

            var matchKeyword =
                string.IsNullOrWhiteSpace(keyword)
                || item.TripCode.ToLowerInvariant().Contains(keyword)
                || item.RequestCode.ToLowerInvariant().Contains(keyword)
                || item.Driver.ToLowerInvariant().Contains(keyword);

            var matchStatus =
                status == "Tất cả trạng thái" || item.Status == status;

            return matchKeyword && matchStatus;
        }

        protected override void OnInitialized(System.EventArgs e)
        {
            base.OnInitialized(e);

            _view = CollectionViewSource.GetDefaultView(TripItems);
            _view.Filter = FilterItem;
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
            => _view?.Refresh();

        private void StatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
            => _view?.Refresh();

        private void NextStep_Click(object sender, RoutedEventArgs e)
        {
            var item =
                (sender as FrameworkElement)?.Tag as TripItem;

            if (item == null) return;

            switch (item.Status)
            {
                case "Chờ Driver xác nhận":
                    item.Status = "Đang lấy hàng";
                    break;

                case "Đang lấy hàng":
                    if (item.PickupDone < item.PickupTotal)
                    {
                        item.PickupDone++;
                    }

                    if (item.PickupDone >= item.PickupTotal)
                    {
                        item.Status = "Đã lấy hết hàng";
                    }
                    break;

                case "Đã lấy hết hàng":
                    item.Status = "Đang giao hàng";
                    break;

                case "Đang giao hàng":
                    if (item.DeliveryDone < item.DeliveryTotal)
                    {
                        item.DeliveryDone++;
                    }

                    if (item.DeliveryDone >= item.DeliveryTotal)
                    {
                        item.Status = "Hoàn thành";
                    }
                    break;

                case "Hoàn thành":
                    MessageBox.Show(
                        "Chuyến đã hoàn thành.",
                        "Quản lý chuyến");
                    break;
            }

            TripGrid.Items.Refresh();
            _view?.Refresh();
        }

        private void FailDelivery_Click(object sender, RoutedEventArgs e)
        {
            var item =
                (sender as FrameworkElement)?.Tag as TripItem;

            if (item == null) return;

            if (item.Status != "Đang giao hàng")
            {
                MessageBox.Show(
                    "Chỉ ghi nhận giao thất bại khi chuyến đang ở giai đoạn giao hàng.",
                    "Quản lý chuyến");
                return;
            }

            item.FailedDeliveries++;
            MessageBox.Show(
                "Đã ghi nhận một điểm giao thất bại ở trạng thái Chờ xử lý. " +
                "Sau chuyến có thể gom các lô thất bại thành yêu cầu mới.",
                "Quản lý chuyến");
        }

        public class TripItem
        {
            public TripItem(
                string tripCode,
                string requestCode,
                string driver,
                int pickupTotal,
                int deliveryTotal,
                string status)
            {
                TripCode = tripCode;
                RequestCode = requestCode;
                Driver = driver;
                PickupTotal = pickupTotal;
                DeliveryTotal = deliveryTotal;
                Status = status;

                if (status == "Đã lấy hết hàng"
                    || status == "Đang giao hàng"
                    || status == "Hoàn thành")
                {
                    PickupDone = pickupTotal;
                }

                if (status == "Hoàn thành")
                {
                    DeliveryDone = deliveryTotal;
                }
            }

            public string TripCode { get; set; }
            public string RequestCode { get; set; }
            public string Driver { get; set; }

            public int PickupTotal { get; set; }
            public int PickupDone { get; set; }

            public int DeliveryTotal { get; set; }
            public int DeliveryDone { get; set; }

            public int FailedDeliveries { get; set; }

            public string Status { get; set; }

            public string PickupDoneText
                => $"{PickupDone}/{PickupTotal}";

            public string DeliveryDoneText
                => $"{DeliveryDone}/{DeliveryTotal}";
        }
    }
}