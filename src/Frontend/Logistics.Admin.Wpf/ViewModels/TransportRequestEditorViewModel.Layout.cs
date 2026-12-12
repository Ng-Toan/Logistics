using Logistics.Contracts.Customers;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestEditorViewModel
{
    public RequestCustomerOption? SelectedCustomer => Customers.FirstOrDefault(c => c.Id == SelectedCustomerId);
    public string CustomerStatusText => SelectedCustomer is { } customer
        ? IsStaff ? (customer.Eligible ? "Đủ điều kiện lập yêu cầu" : "Chưa đủ điều kiện lập yêu cầu")
        : $"{(customer.IsActive == true ? "Đang hoạt động" : "Ngừng hoạt động")} · {(customer.IsEmailVerified == true ? "Email đã xác minh" : "Email chưa xác minh")}"
        : "";
    public string CustomerSelectionHint => !SelectedCustomerId.HasValue ? "Chọn khách hàng để bắt đầu nhập yêu cầu."
        : _originalLotCount > 0 ? "Yêu cầu đã có lô không đổi khách hàng."
        : "Khách hàng phải đang hoạt động và đã xác minh email khi lưu.";
    public bool HasStops => Stops.Count > 0;
    public bool NoStops => !HasStops;
    public bool HasCargos => CargoLots.Count > 0;
    public bool NoCargos => !HasCargos;
    public int PickupCount => Stops.Count(s => s.StopType == "PICKUP");
    public int DeliveryCount => Stops.Count(s => s.StopType == "DELIVERY");
    public string PickupSummaryLabel => PickupCount == 0 ? "Điểm lấy: 0 · Bổ sung" : $"Điểm lấy: {PickupCount}";
    public string DeliverySummaryLabel => DeliveryCount == 0 ? "Điểm giao: 0 · Bổ sung" : $"Điểm giao: {DeliveryCount}";
    public string CargoSummaryLabel => NoCargos ? "Lô hàng: 0 · Bổ sung" : $"Lô hàng: {CargoLots.Count}";
    public bool ShowStopSelectionPrompt => HasStops && SelectedStop is null;
    public bool ShowCargoSelectionPrompt => HasCargos && SelectedLot is null;
    public string RequestSummaryText => NoStops && NoCargos
        ? "Chưa có điểm lấy/giao hoặc lô hàng. Thêm dữ liệu ở hai tab tiếp theo."
        : $"{Stops.Count(s => s.StopType == "PICKUP")} điểm lấy · {Stops.Count(s => s.StopType == "DELIVERY")} điểm giao\n{TotalsText}";

    private void NotifyLayout()
    {
        foreach (var name in new[] { nameof(SelectedCustomer), nameof(CustomerStatusText), nameof(CustomerSelectionHint),
            nameof(HasStops), nameof(NoStops), nameof(HasCargos), nameof(NoCargos),
            nameof(PickupCount), nameof(DeliveryCount), nameof(PickupSummaryLabel), nameof(DeliverySummaryLabel), nameof(CargoSummaryLabel),
            nameof(ShowStopSelectionPrompt), nameof(ShowCargoSelectionPrompt), nameof(RequestSummaryText) })
            OnPropertyChanged(name);
    }
}
