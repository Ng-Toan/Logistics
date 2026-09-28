using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Pricing
{
    public partial class PricingView : UserControl
    {
        public ObservableCollection<PricingItem> PricingItems { get; } = new();
        private ICollectionView _view;
        private PricingItem? _editing;

        public PricingView()
        {
            InitializeComponent();
            DataContext = this;

            PricingItems.Add(new PricingItem("BG001", 0, 10, 15000, "Đang áp dụng"));
            PricingItems.Add(new PricingItem("BG002", 10.01, 50, 13500, "Đang áp dụng"));
            PricingItems.Add(new PricingItem("BG003", 50.01, 200, 12000, "Đang áp dụng"));
            PricingItems.Add(new PricingItem("BG004", 200.01, 9999, 10500, "Tạm ngưng"));

            _view = CollectionViewSource.GetDefaultView(PricingItems);
            _view.Filter = FilterItem;
        }

        private bool FilterItem(object obj)
        {
            if (obj is not PricingItem item) return false;

            var keyword = (SearchBox?.Text ?? "").Trim().ToLowerInvariant();
            var status = (StatusFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Tất cả trạng thái";

            var matchKeyword = string.IsNullOrWhiteSpace(keyword)
                || item.Code.ToLowerInvariant().Contains(keyword)
                || item.Status.ToLowerInvariant().Contains(keyword);

            var matchStatus = status == "Tất cả trạng thái" || item.Status == status;
            return matchKeyword && matchStatus;
        }

        private void RefreshFilter() => _view?.Refresh();
        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshFilter();
        private void StatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshFilter();

        private void AddPricing_Click(object sender, RoutedEventArgs e)
        {
            _editing = null;
            FromKgBox.Text = "";
            ToKgBox.Text = "";
            PriceBox.Text = "";
            StatusBox.SelectedIndex = 0;
            EditPanel.Visibility = Visibility.Visible;
        }

        private void EditPricing_Click(object sender, RoutedEventArgs e)
        {
            _editing = (sender as FrameworkElement)?.Tag as PricingItem;
            if (_editing == null) return;

            FromKgBox.Text = _editing.FromKg.ToString(CultureInfo.InvariantCulture);
            ToKgBox.Text = _editing.ToKg.ToString(CultureInfo.InvariantCulture);
            PriceBox.Text = _editing.PricePerKg.ToString(CultureInfo.InvariantCulture);
            StatusBox.SelectedIndex = _editing.Status == "Đang áp dụng" ? 0 : 1;
            EditPanel.Visibility = Visibility.Visible;
        }

        private void SavePricing_Click(object sender, RoutedEventArgs e)
        {
            if (!double.TryParse(FromKgBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var fromKg) ||
                !double.TryParse(ToKgBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var toKg) ||
                !decimal.TryParse(PriceBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var price))
            {
                MessageBox.Show("Vui lòng nhập đúng dữ liệu khối lượng và đơn giá.", "Bảng giá");
                return;
            }

            if (fromKg < 0 || toKg <= fromKg || price <= 0)
            {
                MessageBox.Show("Khoảng khối lượng hoặc đơn giá chưa hợp lệ.", "Bảng giá");
                return;
            }

            var status = (StatusBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Đang áp dụng";

            if (_editing == null)
            {
                var next = PricingItems.Count + 1;
                PricingItems.Add(new PricingItem($"BG{next:000}", fromKg, toKg, price, status));
            }
            else
            {
                _editing.FromKg = fromKg;
                _editing.ToKg = toKg;
                _editing.PricePerKg = price;
                _editing.Status = status;
                _editing.UpdatedAt = DateTime.Now.ToString("dd/MM/yyyy HH:mm");
                PricingGrid.Items.Refresh();
            }

            EditPanel.Visibility = Visibility.Collapsed;
            RefreshFilter();
        }

        private void CancelPricing_Click(object sender, RoutedEventArgs e)
            => EditPanel.Visibility = Visibility.Collapsed;

        private void DeletePricing_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as FrameworkElement)?.Tag as PricingItem;
            if (item == null) return;

            if (MessageBox.Show($"Xóa {item.Code}?", "Xác nhận", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                PricingItems.Remove(item);
        }

        public class PricingItem
        {
            public PricingItem(string code, double fromKg, double toKg, decimal pricePerKg, string status)
            {
                Code = code;
                FromKg = fromKg;
                ToKg = toKg;
                PricePerKg = pricePerKg;
                Status = status;
                UpdatedAt = DateTime.Now.ToString("dd/MM/yyyy HH:mm");
            }

            public string Code { get; set; }
            public double FromKg { get; set; }
            public double ToKg { get; set; }
            public decimal PricePerKg { get; set; }
            public string Status { get; set; }
            public string UpdatedAt { get; set; }
        }
    }
}