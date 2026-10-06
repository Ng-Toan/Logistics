using System.Net;

namespace Logistics.Admin.Wpf.Services.Maps;

public enum GeoApiFailure { InvalidInput, SessionExpired, Forbidden, Timeout, Connection, Provider, ServiceAreaUnavailable, InvalidResponse, NoRoute, Server }

public sealed class GeoApiException(GeoApiFailure failure, HttpStatusCode? statusCode = null) : Exception(failure switch
{
    GeoApiFailure.InvalidInput => "Địa chỉ hoặc tọa độ gửi lên không hợp lệ. Hãy kiểm tra dữ liệu nhập.",
    GeoApiFailure.SessionExpired => "Phiên đăng nhập đã hết hạn hoặc không còn hợp lệ. Vui lòng đăng nhập lại.",
    GeoApiFailure.Forbidden => "Tài khoản không đủ quyền sử dụng chức năng bản đồ Admin.",
    GeoApiFailure.Timeout => "API hoặc dịch vụ địa chỉ phản hồi quá lâu. Vui lòng thử lại.",
    GeoApiFailure.Connection => "Không thể kết nối API hoặc dịch vụ địa chỉ. Kiểm tra API đang chạy và kết nối mạng.",
    GeoApiFailure.Provider => "Dịch vụ địa chỉ đang lỗi. Vui lòng thử lại sau.",
    GeoApiFailure.ServiceAreaUnavailable => "Dữ liệu ranh giới vùng phục vụ chưa khả dụng; chưa thể kết luận trong hoặc ngoài vùng.",
    GeoApiFailure.InvalidResponse => "API hoặc dịch vụ địa chỉ trả dữ liệu không hợp lệ. Vui lòng thử lại.",
    GeoApiFailure.NoRoute => "Không tìm thấy đường đi giữa hai điểm. Hãy chọn điểm khác hoặc thử lại sau.",
    _ => "API gặp lỗi. Vui lòng thử lại sau."
})
{
    public GeoApiFailure Failure { get; } = failure;
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public double? ElapsedMilliseconds { get; internal set; }
}
