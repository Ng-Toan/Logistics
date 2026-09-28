using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Models;
using System.Collections.ObjectModel;

namespace Logistics.Admin.Wpf.ViewModels
{
    public class DashboardViewModel : BaseViewModel
    {
        public ObservableCollection<DashboardStat> Stats { get; }

        public ObservableCollection<AlertItem> Alerts { get; }

        public ObservableCollection<TripItem> Trips { get; }

        public DashboardViewModel()
        {
            Stats = new ObservableCollection<DashboardStat>
            {
                new DashboardStat
                {
                    Title = "Chuyến hôm nay",
                    Value = "48",
                    SubValue = "↑ 12,5% so với hôm qua",
                    Icon = "▣"
                },

                new DashboardStat
                {
                    Title = "Giá trị dịch vụ hoàn tất",
                    Value = "12,8 triệu",
                    SubValue = "↑ 8,2% so với hôm qua",
                    Icon = "▤"
                },

                new DashboardStat
                {
                    Title = "Driver đang làm việc",
                    Value = "24 / 32",
                    SubValue = "18 đang giao • 6 sẵn sàng",
                    Icon = "♙"
                },

                new DashboardStat
                {
                    Title = "Tỷ lệ giao đúng hạn",
                    Value = "96,2%",
                    SubValue = "↑ 2,1% so với tuần trước",
                    Icon = "▥"
                }
            };

            Alerts = new ObservableCollection<AlertItem>
            {
                new AlertItem
                {
                    Title = "3 chuyến đang chờ phân công",
                    Description = "Đã đủ điều kiện • Cần bắt đầu trước 15:00",
                    Type = "Warning"
                },

                new AlertItem
                {
                    Title = "1 chuyến có nguy cơ trễ",
                    Description = "TRP-0921-02 • Dự kiến trễ 25 phút",
                    Type = "Danger"
                },

                new AlertItem
                {
                    Title = "1 Driver mất kết nối GPS",
                    Description = "Lý Thanh Sơn • Cập nhật 8 phút trước",
                    Type = "Info"
                }
            };

            Trips = new ObservableCollection<TripItem>
            {
                new TripItem
                {
                    TripCode = "TRP-0921-01",
                    Supplier = "An Phát Foods",
                    DriverName = "Trần Hoàng Nam",
                    Progress = "2 / 3 điểm",
                    ProgressValue = 66,
                    Status = "Đang giao"
                },

                new TripItem
                {
                    TripCode = "TRP-0921-02",
                    Supplier = "Green Farm",
                    DriverName = "Lê Văn Phúc",
                    Progress = "1 / 4 điểm",
                    ProgressValue = 25,
                    Status = "Nguy cơ trễ"
                },

                new TripItem
                {
                    TripCode = "TRP-0921-03",
                    Supplier = "Minh Long Trading",
                    DriverName = "Phan Đức Duy",
                    Progress = "0 / 2 điểm",
                    ProgressValue = 5,
                    Status = "Đang lấy hàng"
                },

                new TripItem
                {
                    TripCode = "TRP-0921-04",
                    Supplier = "Sai Gon Packaging",
                    DriverName = "Lý Thanh Sơn",
                    Progress = "1 / 3 điểm",
                    ProgressValue = 33,
                    Status = "Mất GPS"
                }
            };
        }
    }
}