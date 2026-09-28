using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Requests
{
    public partial class RequestView : UserControl
    {
        public ObservableCollection<RequestItem> RequestItems { get; } = new();
        private ICollectionView _view;
        private RequestItem? _editing;

        public RequestView()
        {
            InitializeComponent();
            DataContext = this;

            RequestItems.Add(new RequestItem(
                "REQ001", "Công ty An Phát", "anphat@example.com",
                850, 2, 3, true, "Chờ báo giá"));

            RequestItems.Add(new RequestItem(
                "REQ002", "Minh Thành Trading", "minhthanh@example.com",
                1450, 1, 2, true, "Chờ hợp đồng"));

            RequestItems.Add(new RequestItem(
                "REQ003", "Tân Khang", "tankhang@example.com",
                320, 1, 1, false, "Chờ xác minh email"));

            RequestItems.Add(new RequestItem(
                "REQ004", "An Gia", "angia@example.com",
                2100, 3, 4, true, "Đã duyệt"));

            _view = CollectionViewSource.GetDefaultView(RequestItems);
            _view.Filter = FilterItem;
        }

        private bool FilterItem(object obj)
        {
            if (obj is not RequestItem item) return false;

            var keyword = (SearchBox?.Text ?? "").Trim().ToLowerInvariant();
            var status = (StatusFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString()
                         ?? "Tất cả trạng thái";

            var matchKeyword =
                string.IsNullOrWhiteSpace(keyword)
                || item.Code.ToLowerInvariant().Contains(keyword)
                || item.Customer.ToLowerInvariant().Contains(keyword)
                || item.Email.ToLowerInvariant().Contains(keyword);

            var matchStatus =
                status == "Tất cả trạng thái" || item.Status == status;

            return matchKeyword && matchStatus;
        }

        private void RefreshFilter() => _view?.Refresh();

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
            => RefreshFilter();

        private void StatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
            => RefreshFilter();

        private void AddRequest_Click(object sender, RoutedEventArgs e)
        {
            _editing = null;
            CustomerBox.Text = "";
            EmailBox.Text = "";
            WeightBox.Text = "";
            PickupCountBox.Text = "1";
            DeliveryCountBox.Text = "1";
            EditPanel.Visibility = Visibility.Visible;
        }

        private void EditRequest_Click(object sender, RoutedEventArgs e)
        {
            _editing = (sender as FrameworkElement)?.Tag as RequestItem;
            if (_editing == null) return;

            CustomerBox.Text = _editing.Customer;
            EmailBox.Text = _editing.Email;
            WeightBox.Text = _editing.Weight.ToString(CultureInfo.InvariantCulture);
            PickupCountBox.Text = _editing.PickupCount.ToString();
            DeliveryCountBox.Text = _editing.DeliveryCount.ToString();

            EditPanel.Visibility = Visibility.Visible;
        }

        private void SaveRequest_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(CustomerBox.Text)
                || string.IsNullOrWhiteSpace(EmailBox.Text)
                || !double.TryParse(
                    WeightBox.Text,
                    NumberStyles.Any,
                    CultureInfo.InvariantCulture,
                    out var weight)
                || !int.TryParse(PickupCountBox.Text, out var pickupCount)
                || !int.TryParse(DeliveryCountBox.Text, out var deliveryCount)
                || weight <= 0
                || pickupCount <= 0
                || deliveryCount <= 0)
            {
                MessageBox.Show(
                    "Vui lòng nhập đúng khách hàng, email, khối lượng và số điểm.",
                    "Yêu cầu vận chuyển");
                return;
            }

            if (_editing == null)
            {
                var code = $"REQ{RequestItems.Count + 1:000}";

                RequestItems.Add(
                    new RequestItem(
                        code,
                        CustomerBox.Text.Trim(),
                        EmailBox.Text.Trim(),
                        weight,
                        pickupCount,
                        deliveryCount,
                        false,
                        "Chờ xác minh email"));
            }
            else
            {
                _editing.Customer = CustomerBox.Text.Trim();
                _editing.Email = EmailBox.Text.Trim();
                _editing.Weight = weight;
                _editing.PickupCount = pickupCount;
                _editing.DeliveryCount = deliveryCount;

                RequestGrid.Items.Refresh();
            }

            EditPanel.Visibility = Visibility.Collapsed;
            RefreshFilter();
        }

        private void CancelEdit_Click(object sender, RoutedEventArgs e)
            => EditPanel.Visibility = Visibility.Collapsed;

        private void VerifyEmail_Click(object sender, RoutedEventArgs e)
        {
            var item =
                (sender as FrameworkElement)?.Tag as RequestItem;

            if (item == null) return;

            if (item.Status == "Đã hủy")
            {
                MessageBox.Show(
                    "Yêu cầu đã hủy.",
                    "Yêu cầu vận chuyển");
                return;
            }

            item.EmailVerified = true;

            if (item.Status == "Chờ xác minh email"
                || item.Status == "Bản nháp")
            {
                item.Status = "Chờ báo giá";
            }

            RequestGrid.Items.Refresh();
            RefreshFilter();
        }

        private void Advance_Click(object sender, RoutedEventArgs e)
        {
            var item =
                (sender as FrameworkElement)?.Tag as RequestItem;

            if (item == null) return;

            if (!item.EmailVerified)
            {
                MessageBox.Show(
                    "Khách hàng phải xác minh email trước.",
                    "Yêu cầu vận chuyển");
                return;
            }

            switch (item.Status)
            {
                case "Chờ báo giá":
                    item.Status = "Chờ hợp đồng";
                    break;

                case "Chờ hợp đồng":
                    item.Status = "Đã duyệt";
                    break;

                case "Đã duyệt":
                    MessageBox.Show(
                        "Yêu cầu đã được duyệt và đủ điều kiện để dùng trong bước tạo chuyến.",
                        "Yêu cầu vận chuyển");
                    break;

                case "Đã hủy":
                    MessageBox.Show(
                        "Không thể tiếp tục yêu cầu đã hủy.",
                        "Yêu cầu vận chuyển");
                    break;

                default:
                    item.Status = "Chờ báo giá";
                    break;
            }

            RequestGrid.Items.Refresh();
            RefreshFilter();
        }

        private void CancelRequest_Click(object sender, RoutedEventArgs e)
        {
            var item =
                (sender as FrameworkElement)?.Tag as RequestItem;

            if (item == null) return;

            if (item.Status == "Đã duyệt")
            {
                MessageBox.Show(
                    "Yêu cầu đã hoàn tất hợp đồng nên không hủy ở bước này.",
                    "Yêu cầu vận chuyển");
                return;
            }

            item.Status = "Đã hủy";
            RequestGrid.Items.Refresh();
            RefreshFilter();
        }

        public class RequestItem
        {
            public RequestItem(
                string code,
                string customer,
                string email,
                double weight,
                int pickupCount,
                int deliveryCount,
                bool emailVerified,
                string status)
            {
                Code = code;
                Customer = customer;
                Email = email;
                Weight = weight;
                PickupCount = pickupCount;
                DeliveryCount = deliveryCount;
                EmailVerified = emailVerified;
                Status = status;
            }

            public string Code { get; set; }
            public string Customer { get; set; }
            public string Email { get; set; }
            public double Weight { get; set; }
            public int PickupCount { get; set; }
            public int DeliveryCount { get; set; }
            public bool EmailVerified { get; set; }
            public string EmailVerifiedText
                => EmailVerified ? "Đã xác minh" : "Chưa xác minh";
            public string Status { get; set; }
        }
    }
}