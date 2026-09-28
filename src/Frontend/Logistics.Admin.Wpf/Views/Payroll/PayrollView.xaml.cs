using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Views.Payroll
{
    public partial class PayrollView : UserControl
    {
        public ObservableCollection<PayrollItem> PayrollItems { get; } = new();

        public PayrollView()
        {
            InitializeComponent();
            DataContext = this;

            PayrollItems.Add(new PayrollItem("DRV01 - Nguyễn Văn Nam", 18, 426.5, 5500, 300000));
            PayrollItems.Add(new PayrollItem("DRV02 - Trần Minh Khoa", 21, 518.2, 5500, 450000));
            PayrollItems.Add(new PayrollItem("DRV05 - Võ Hoàng Phúc", 15, 389.7, 5500, 250000));
        }

        private bool TryGetRate(out decimal rate)
        {
            if (!decimal.TryParse(RateBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out rate) || rate <= 0)
            {
                MessageBox.Show("Đơn giá/km chưa hợp lệ.", "Bảng lương");
                return false;
            }
            return true;
        }

        private void Recalculate_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetRate(out var rate)) return;

            var item = (sender as FrameworkElement)?.Tag as PayrollItem;
            if (item == null) return;

            item.RatePerKm = rate;
            PayrollGrid.Items.Refresh();
        }

        private void RecalculateAll_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetRate(out var rate)) return;

            foreach (var item in PayrollItems)
                item.RatePerKm = rate;

            PayrollGrid.Items.Refresh();
        }

        public class PayrollItem
        {
            public PayrollItem(string driver, int trips, double distanceKm, decimal ratePerKm, decimal bonus)
            {
                Driver = driver;
                Trips = trips;
                DistanceKm = distanceKm;
                RatePerKm = ratePerKm;
                Bonus = bonus;
            }

            public string Driver { get; set; }
            public int Trips { get; set; }
            public double DistanceKm { get; set; }
            public decimal RatePerKm { get; set; }
            public decimal Bonus { get; set; }
            public decimal Total => (decimal)DistanceKm * RatePerKm + Bonus;
        }
    }
}