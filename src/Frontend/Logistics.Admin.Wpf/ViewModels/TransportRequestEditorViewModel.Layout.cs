using Logistics.Contracts.Customers;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestEditorViewModel
{
    public CustomerResponse? SelectedCustomer => Customers.FirstOrDefault(c => c.Id == SelectedCustomerId);
    public string CustomerStatusText => SelectedCustomer is { } customer
        ? $"{(customer.IsActive ? "Đang hoạt động" : "Ngừng hoạt động")} · {(customer.IsEmailVerified ? "Email đã xác minh" : "Email chưa xác minh")}"
        : "";
    public string CustomerSelectionHint => !SelectedCustomerId.HasValue ? "Chọn khách hàng để bắt đầu nhập yêu cầu."
        : _originalLotCount > 0 ? "Yêu cầu đã có lô không đổi khách hàng."
        : "Khách hàng phải đang hoạt động và đã xác minh email khi lưu.";
    public bool HasStops => Stops.Count > 0;
    public bool NoStops => !HasStops;
    public bool HasCargos => CargoLots.Count > 0;
    public bool NoCargos => !HasCargos;
    public bool ShowStopSelectionPrompt => HasStops && SelectedStop is null;
    public bool ShowCargoSelectionPrompt => HasCargos && SelectedLot is null;
    public string RequestSummaryText => NoStops && NoCargos
        ? "Chưa có điểm lấy/giao hoặc lô hàng. Thêm dữ liệu ở hai tab tiếp theo."
        : $"{Stops.Count(s => s.StopType == "PICKUP")} điểm lấy · {Stops.Count(s => s.StopType == "DELIVERY")} điểm giao\n{TotalsText}";

    private void NotifyLayout()
    {
        foreach (var name in new[] { nameof(SelectedCustomer), nameof(CustomerStatusText), nameof(CustomerSelectionHint),
            nameof(HasStops), nameof(NoStops), nameof(HasCargos), nameof(NoCargos),
            nameof(ShowStopSelectionPrompt), nameof(ShowCargoSelectionPrompt), nameof(RequestSummaryText) })
            OnPropertyChanged(name);
    }
}
