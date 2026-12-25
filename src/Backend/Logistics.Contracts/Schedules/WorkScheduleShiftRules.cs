namespace Logistics.Contracts.Schedules;

public static class WorkScheduleShiftRules
{
    public const decimal HeavyVehicleWeightThresholdKg = 2500m;
    public const string HeavyVehicleCodeFallback = "TRUCK_2_5T";

    public static bool IsNightShiftOnlyVehicle(string? vehicleTypeCode, decimal? maxWeightKg)
    {
        if (maxWeightKg.HasValue && maxWeightKg.Value >= HeavyVehicleWeightThresholdKg)
        {
            return true;
        }

        return string.Equals(
            vehicleTypeCode?.Trim(),
            HeavyVehicleCodeFallback,
            StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsShiftAllowedForVehicle(
        string entryType,
        string? shiftCode,
        string? vehicleTypeCode,
        decimal? maxWeightKg)
    {
        if (!string.Equals(entryType?.Trim(), "SHIFT", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IsNightShiftOnlyVehicle(vehicleTypeCode, maxWeightKg))
        {
            return true;
        }

        return string.Equals(shiftCode?.Trim(), "NIGHT", StringComparison.OrdinalIgnoreCase);
    }

    public static string HeavyVehicleNightOnlyMessage(string? driverName = null)
    {
        if (string.IsNullOrWhiteSpace(driverName))
        {
            return "Tài xế chạy xe từ 2,5 tấn (2.500 kg) trở lên chỉ được xếp Ca tối (22:00–06:00).";
        }

        return $"Tài xế {driverName} chạy xe từ 2,5 tấn (2.500 kg) trở lên chỉ được xếp Ca tối (22:00–06:00).";
    }
}
