using System;
using System.Windows;
using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Views.Reports
{
    public partial class ReportView : UserControl
    {
        private int _refreshCount;

        public ReportView()
        {
            InitializeComponent();
        }

        private void RefreshReport_Click(object sender, RoutedEventArgs e)
        {
            _refreshCount++;

            var completedTrips = 128 + _refreshCount;
            var revenue = 286_400_000m + (_refreshCount * 1_250_000m);
            var cost = 154_800_000m + (_refreshCount * 420_000m);
            var profit = revenue - cost;

            CompletedTripsText.Text = completedTrips.ToString();
            RevenueText.Text = $"{revenue:N0} đ";
            CostText.Text = $"{cost:N0} đ";
            ProfitText.Text = $"{profit:N0} đ";

            SummaryText.Text =
                $"Cập nhật lúc {DateTime.Now:HH:mm:ss}. " +
                $"Đã hoàn thành {completedTrips} chuyến; " +
                $"doanh thu {revenue:N0} đ; " +
                $"chi phí {cost:N0} đ; " +
                $"lợi nhuận {profit:N0} đ.";
        }
    }
}