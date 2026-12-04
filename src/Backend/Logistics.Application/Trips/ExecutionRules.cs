using Logistics.Contracts.Trips;

namespace Logistics.Application.Trips;

public static class ExecutionRules
{
    public static bool IsConsistentRemainder(decimal quantity, decimal weightKg)
        => quantity == 0 && weightKg == 0 || quantity > 0 && weightKg > 0;

    public static string RemainderIssue(string lotCode, decimal quantity, decimal weightKg)
        => $"Lô {lotCode}: còn {quantity} đơn vị và {weightKg} kg. Kiểm tra lại số lượng và kg thực tế: phần còn giữ phải cùng dương hoặc cùng bằng 0.";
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
