using System.Windows;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public partial class TripDetailWindow : Window
{
    internal TripDetailWindow(TripDetailResponse detail)
    {
        InitializeComponent();
        DataContext = new DetailViewModel(detail);
    }

    public sealed class DetailViewModel
    {
        public DetailViewModel(TripDetailResponse detail)
        {
            TripCode = detail.Trip.TripCode;
            RequestCode = detail.Trip.RequestCode;
            CustomerName = detail.Trip.CustomerName;
            Status = detail.Trip.Status switch
            {
                "WaitingAssignment" => "Chờ phân công",
                "AwaitingDriverResponse" => "Chờ tài xế phản hồi",
                "Assigned" => "Đã phân công",
                "InProgress" => "Đang thực hiện",
                "Completed" => "Đã hoàn thành",
                _ => detail.Trip.Status
            };
            PlannedStart = Format(detail.Trip.PlannedStartAt);
            PlannedEnd = Format(detail.Trip.PlannedEndAt);
            Contract = $"{detail.ContractNumber ?? "—"} · {detail.ContractStatus ?? "—"}";
            Deposit = detail.DepositStatus ?? "—";
            Stops = detail.Stops.Select(stop => new StopViewModel(
                $"{stop.SequenceNumber:00} · {(stop.StopType == "Pickup" ? "Điểm lấy hàng" : "Điểm giao hàng")}",
                stop.Address,
                $"Liên hệ: {stop.ContactName} · {stop.ContactPhone}",
                $"Khung giờ: {Format(stop.WindowStartAt)} – {Format(stop.WindowEndAt)}",
                string.IsNullOrWhiteSpace(stop.Note) ? "" : $"Ghi chú: {stop.Note}"))
                .ToArray();
            CargoLots = detail.CargoLots.Select(cargo => new CargoViewModel(
                $"{cargo.CargoName} · {cargo.CargoCode}",
                $"{cargo.Quantity} {cargo.Unit} · {cargo.WeightKg} kg · " +
                $"Lấy tại điểm #{detail.Stops.FirstOrDefault(stop => stop.RequestStopId == cargo.PickupStopId)?.SequenceNumber} · " +
                $"Giao tại điểm #{detail.Stops.FirstOrDefault(stop => stop.RequestStopId == cargo.DeliveryStopId)?.SequenceNumber}"))
                .ToArray();
        }

        public string TripCode { get; }
        public string RequestCode { get; }
        public string CustomerName { get; }
        public string Status { get; }
        public string PlannedStart { get; }
        public string PlannedEnd { get; }
        public string Contract { get; }
        public string Deposit { get; }
        public IReadOnlyList<StopViewModel> Stops { get; }
        public IReadOnlyList<CargoViewModel> CargoLots { get; }

        private static string Format(DateTimeOffset? value) => value is null ? "—" : Format(value.Value);
        private static string Format(DateTimeOffset value) => value.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    }

    public sealed record StopViewModel(string Heading, string Address, string Contact, string Window, string Note);
    public sealed record CargoViewModel(string Heading, string Description);
}
