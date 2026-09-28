using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Views.Settings
{
    public partial class SettingsView : UserControl
    {
        public SettingsView()
        {
            InitializeComponent();
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TimeoutBox.Text, out var timeout) || timeout <= 0 ||
                !decimal.TryParse(DepositBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var deposit) ||
                deposit < 0 || deposit > 100 ||
                !decimal.TryParse(SalaryRateBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var rate) ||
                rate <= 0)
            {
                MessageBox.Show("Vui lòng kiểm tra lại các giá trị cấu hình.", "Cấu hình hệ thống");
                return;
            }

            MessageBox.Show("Đã lưu cấu hình demo.", "Cấu hình hệ thống");
        }
    }
}
