using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Routes
{
    public partial class RouteView : UserControl
    {
        public ObservableCollection<RouteItem> RouteItems { get; } = new();

        private void MapTest_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var window = App.Services.GetRequiredService<Maps.MapTestWindow>();
                window.Owner = Window.GetWindow(this);
                window.Show();
            }
            catch (InvalidOperationException)
            {
                MessageBox.Show("Không mở được Map Test. Kiểm tra mapsettings.json và mapsettings.local.json.", "Map Test");
            }
        }

        public RouteView()
        {
            InitializeComponent();
            DataContext = this;

            RouteItems.Add(
                new RouteItem(
                    "TRIP-021",
                    "Kho A → Kho B",
                    "Khách 1 → Khách 2 → Khách 3",
                    31.8,
                    "01:25",
                    "Đã tính"));

            RouteItems.Add(
                new RouteItem(
                    "TRIP-022",
                    "Kho C",
                    "Khách 4 → Khách 5",
                    18.6,
                    "00:52",
                    "Đã tính"));

            RouteItems.Add(
                new RouteItem(
                    "TRIP-023",
                    "Kho A → Kho D → Kho E",
                    "Khách 6",
                    44.3,
                    "01:48",
                    "Chờ tính lại"));
        }

        private void RecalculateRoute_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (RouteGrid.SelectedItem is not RouteItem item)
            {
                MessageBox.Show(
                    "Hãy chọn một chuyến trước.",
                    "Tuyến đường");
                return;
            }

            item.DistanceKm =
                Math.Round(item.DistanceKm * 0.94, 1);

            var minutes =
                Math.Max(
                    20,
                    (int)Math.Round(item.DistanceKm * 2.4));

            item.Eta =
                $"{minutes / 60:00}:{minutes % 60:00}";

            item.Status = "Đã tính lại";

            RouteGrid.Items.Refresh();

            RouteMessage.Text =
                $"{item.TripCode}: đã tính lại tuyến. " +
                $"Thứ tự vẫn đảm bảo lấy hết hàng trước rồi mới giao.";
        }

        private void StartRoute_Click(
            object sender,
            RoutedEventArgs e)
        {
            var item =
                (sender as FrameworkElement)?.Tag as RouteItem;

            if (item == null) return;

            item.Status = "Đang chạy";
            RouteGrid.Items.Refresh();

            RouteMessage.Text =
                $"{item.TripCode}: Driver bắt đầu tuyến lấy hàng.";
        }

        public class RouteItem
        {
            public RouteItem(
                string tripCode,
                string pickupRoute,
                string deliveryRoute,
                double distanceKm,
                string eta,
                string status)
            {
                TripCode = tripCode;
                PickupRoute = pickupRoute;
                DeliveryRoute = deliveryRoute;
                DistanceKm = distanceKm;
                Eta = eta;
                Status = status;
            }

            public string TripCode { get; set; }
            public string PickupRoute { get; set; }
            public string DeliveryRoute { get; set; }
            public double DistanceKm { get; set; }
            public string Eta { get; set; }
            public string Status { get; set; }
        }
    }
}
