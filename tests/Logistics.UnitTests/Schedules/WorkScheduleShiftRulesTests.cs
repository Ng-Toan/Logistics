using Logistics.Contracts.Schedules;

namespace Logistics.UnitTests.Schedules;

public sealed class WorkScheduleShiftRulesTests
{
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("TRUCK_1T", 1000.0, false)]
    [InlineData("TRUCK_2_49T", 2499.999, false)]
    [InlineData("CUSTOM_HEAVY", 2500.0, true)]
    [InlineData("CUSTOM_HEAVY", 3500.0, true)]
    [InlineData("TRUCK_2_5T", 1500.0, true)]
    [InlineData("truck_2_5t", null, true)]
    [InlineData("  Truck_2_5T  ", 2000.0, true)]
    public void IsNightShiftOnlyVehicleEvaluatesWeightAndCodeFallback(
        string? code,
        double? maxWeightKg,
        bool expected)
    {
        decimal? weight = maxWeightKg.HasValue ? Convert.ToDecimal(maxWeightKg.Value) : null;
        var actual = WorkScheduleShiftRules.IsNightShiftOnlyVehicle(code, weight);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("SHIFT", "MORNING", "TRUCK_2_5T", 2500.0, false)]
    [InlineData("SHIFT", "AFTERNOON", "CUSTOM_HEAVY", 2500.0, false)]
    [InlineData("SHIFT", "NIGHT", "TRUCK_2_5T", 2500.0, true)]
    [InlineData("SHIFT", "night", "truck_2_5t", null, true)]
    [InlineData("SHIFT", "MORNING", "TRUCK_2_49T", 2499.999, true)]
    [InlineData("SHIFT", "AFTERNOON", null, null, true)]
    [InlineData("LEAVE", null, "TRUCK_2_5T", 2500.0, true)]
    [InlineData("DAY_OFF", null, "TRUCK_2_5T", 2500.0, true)]
    [InlineData("leave", "MORNING", "CUSTOM_HEAVY", 5000.0, true)]
    public void IsShiftAllowedForVehicleAllowsOnlyNightForHeavyShift(
        string entryType,
        string? shiftCode,
        string? vehicleCode,
        double? maxWeightKg,
        bool expected)
    {
        decimal? weight = maxWeightKg.HasValue ? Convert.ToDecimal(maxWeightKg.Value) : null;
        var actual = WorkScheduleShiftRules.IsShiftAllowedForVehicle(entryType, shiftCode, vehicleCode, weight);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void HeavyVehicleNightOnlyMessageMentionsThresholdAndNightHours()
    {
        var generic = WorkScheduleShiftRules.HeavyVehicleNightOnlyMessage();
        var named = WorkScheduleShiftRules.HeavyVehicleNightOnlyMessage("Nguyễn Văn A");

        Assert.Contains("2,5 tấn", generic);
        Assert.Contains("22:00–06:00", generic);
        Assert.Contains("Nguyễn Văn A", named);
    }
}
