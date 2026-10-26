using System.Text;

namespace Logistics.Infrastructure.TransportRequests;

public static class ExcelTemplateV1
{
    public const string RequestSheet = "Yêu cầu";
    public const string StopsSheet = "Điểm";
    public const string LotsSheet = "Lô hàng";
    public static IReadOnlyList<string> RequestColumns { get; } = Array.AsReadOnly(new[]
        { "Phiên bản mẫu", "Mã khách hàng", "Thời gian lấy dự kiến", "Thời gian giao dự kiến" });
    public static IReadOnlyList<string> StopColumns { get; } = Array.AsReadOnly(new[]
        { "Mã điểm", "Loại điểm", "Thứ tự", "Người liên hệ", "Số điện thoại", "Địa chỉ", "Bắt đầu khung giờ", "Kết thúc khung giờ", "Ghi chú" });
    public static IReadOnlyList<string> LotColumns { get; } = Array.AsReadOnly(new[]
        { "Mã lô", "Tên hàng", "Đơn vị", "Số lượng", "Tổng khối lượng (kg)", "Tổng thể tích (m³)", "Giá trị khai báo", "Mã điểm lấy", "Mã điểm giao", "Lưu ý xử lý" });
    internal static string Normalize(string value) => value.Trim().Normalize(NormalizationForm.FormC);
}
