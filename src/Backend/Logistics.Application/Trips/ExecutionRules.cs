using Logistics.Contracts.Trips;

namespace Logistics.Application.Trips;

public static class ExecutionRules
{
    public static string? ValidateActual(CargoActual row, decimal expectedQuantity, decimal expectedWeight,
        decimal availableQuantity, decimal availableWeight)
    {
        if (row.Quantity < 0 || row.WeightKg < 0 || row.Quantity > expectedQuantity || row.WeightKg > expectedWeight
            || row.Quantity > availableQuantity || row.WeightKg > availableWeight)
            return "Số lượng/khối lượng không được âm hoặc vượt kế hoạch/thực nhận của đúng lô.";
        if (decimal.Round(row.Quantity, 3) != row.Quantity || decimal.Round(row.WeightKg, 3) != row.WeightKg)
            return "Số lượng và kg tối đa 3 chữ số thập phân.";
        if ((row.Quantity == 0) != (row.WeightKg == 0)) return "Lượng bằng 0 phải đi cùng khối lượng bằng 0; hàng thực nhận cần nhập cả lượng và kg.";
        if ((row.Quantity < availableQuantity || row.WeightKg < availableWeight || row.Quantity == 0)
            && string.IsNullOrWhiteSpace(row.Reason)) return "Thiếu hoặc không lấy/giao được hàng phải có lý do.";
        return null;
    }
}
