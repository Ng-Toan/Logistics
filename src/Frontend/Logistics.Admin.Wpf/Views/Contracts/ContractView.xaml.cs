using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Logistics.Admin.Wpf.Views.Contracts
{
    public partial class ContractView : UserControl
    {
        public ObservableCollection<ContractItem> ContractItems { get; } = new();
        private ICollectionView? _view;

        public ContractView()
        {
            InitializeComponent();
            DataContext = this;

            ContractItems.Add(new ContractItem("HD001", "Q002", "Minh Long", 1780000m, 30, "Chờ đặt cọc"));
            ContractItems.Add(new ContractItem("HD002", "Q005", "Tân Phú Logistics", 6250000m, 30, "Đã đặt cọc"));
            ContractItems.Add(new ContractItem("HD003", "Q006", "An Khang", 3120000m, 40, "Hoàn tất"));

            _view = CollectionViewSource.GetDefaultView(ContractItems);
            _view.Filter = FilterItem;
        }

        private bool FilterItem(object obj)
        {
            if (obj is not ContractItem item) return false;
            var key = (SearchBox?.Text ?? "").Trim().ToLowerInvariant();
            var status = (StatusFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Tất cả trạng thái";
            var match = string.IsNullOrWhiteSpace(key)
                        || item.Code.ToLowerInvariant().Contains(key)
                        || item.Customer.ToLowerInvariant().Contains(key)
                        || item.QuoteCode.ToLowerInvariant().Contains(key);
            return match && (status == "Tất cả trạng thái" || item.Status == status);
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();
        private void StatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => _view?.Refresh();

        private void ConfirmDeposit_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as FrameworkElement)?.Tag as ContractItem;
            if (item == null) return;

            if (item.Status == "Hoàn tất")
            {
                MessageBox.Show("Hợp đồng đã hoàn tất.", "Hợp đồng");
                return;
            }

            item.Status = "Đã đặt cọc";
            ContractGrid.Items.Refresh();
            MessageBox.Show($"Đã xác nhận khoản cọc {item.DepositAmount:N0} đ cho {item.Code}.", "Hợp đồng");
        }

        private void CompleteContract_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as FrameworkElement)?.Tag as ContractItem;
            if (item == null) return;

            if (item.Status != "Đã đặt cọc")
            {
                MessageBox.Show("Chỉ hoàn tất hợp đồng sau khi đã xác nhận tiền đặt cọc.", "Hợp đồng");
                return;
            }

            item.Status = "Hoàn tất";
            ContractGrid.Items.Refresh();
        }

        public class ContractItem
        {
            public ContractItem(string code, string quoteCode, string customer, decimal total, int depositPercent, string status)
            {
                Code = code;
                QuoteCode = quoteCode;
                Customer = customer;
                Total = total;
                DepositPercent = depositPercent;
                Status = status;
            }

            public string Code { get; set; }
            public string QuoteCode { get; set; }
            public string Customer { get; set; }
            public decimal Total { get; set; }
            public int DepositPercent { get; set; }
            public decimal DepositAmount => Total * DepositPercent / 100m;
            public string Status { get; set; }
        }
    }
}