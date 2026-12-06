using System.Globalization;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class AiTimePlanCard(AiTimePlan value, int number)
{
    public string Title => $"{(value.Kind == "Trial" ? "Phương án thử" : value.SourceType == "Request" ? "Theo hồ sơ" : "Theo đề xuất")} {number} · {(value.SourceRequestCode is { } code ? code + " · " : "")}{value.Id.ToString("N")[..8]}";
    public string Text => $"Nguồn v{value.SourceVersion} · {value.SourceFingerprint}\n" +
        $"Giờ lấy gốc: {Time(value.OriginalStartAt)}\nGiờ khách yêu cầu gốc: {Time(value.OriginalDesiredDeliveryAt)}\n" +
        $"Giờ bắt đầu thử: {Override(value.Overrides.StartAt)}\nGiờ giao thử: {Override(value.Overrides.DesiredDeliveryAt)}\n" +
        (value.Kind == "Trial" ? $"Theo mốc gốc: bắt đầu {Time(value.Baseline.StartAt)}, hoàn tất {Time(value.Baseline.CompletionAt)}, chiếm lịch đến {Time(value.Baseline.OccupiedUntil)}\n" : "") +
        $"{value.Plan.Outcome}\nBắt đầu: {Time(value.Plan.StartAt)}\nHoàn tất: {Time(value.Plan.CompletionAt)}\nChiếm lịch đến: {Time(value.Plan.OccupiedUntil)}\n" +
        $"Di chuyển: {Minutes(value.Plan.TravelSeconds)} · Bốc/dỡ: {Minutes(value.Plan.HandlingSeconds)} · Dự phòng: {Minutes(value.Plan.BufferSeconds)}\n" +
        $"Mốc giao của phương án: {Time(value.Plan.DesiredDeliveryAt)}\nChênh với mốc giao phương án: {Minutes(value.Plan.DeliveryDifferenceSeconds)}\n" +
        $"Chênh với giờ khách gốc: {Minutes(value.OriginalDeliveryDifferenceSeconds)}\nHoàn tất so với theo mốc gốc: {Minutes(value.CompletionDifferenceSeconds)}\n" +
        string.Join("\n", value.Plan.Issues.Select(i => i.Message)) + "\n" + string.Join("\n", value.UncheckedConditions) +
        $"\nChưa sửa hồ sơ, chưa đặt lịch. Giờ thử chưa được khách đồng ý.\nCăn cứ phương án: {value.Plan.Basis}";
    private static string Override(DateTimeOffset? value) => value is null ? "Giữ mốc gốc" : Time(value);
    private static string Time(DateTimeOffset? value) => value?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm:ss 'UTC+7'", CultureInfo.InvariantCulture) ?? "Chưa có";
    private static string Minutes(double? value) => value is { } seconds ? (seconds / 60).ToString("0.###", CultureInfo.InvariantCulture) + " phút" : "Chưa đủ căn cứ";
}
