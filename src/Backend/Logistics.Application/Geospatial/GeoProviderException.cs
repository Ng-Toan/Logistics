namespace Logistics.Application.Geospatial;

public enum GeoFailure
{
    NoRoute,
    Timeout,
    Connection,
    Http,
    InvalidResponse,
    ServiceAreaUnavailable
}

// Messages are deliberately fixed; never expose a provider body, URL or exception to HTTP clients.
public sealed class GeoProviderException(GeoFailure failure) : Exception(failure switch
{
    GeoFailure.NoRoute => "Không tìm thấy tuyến đường giữa các điểm đã chọn.",
    GeoFailure.Timeout => "Dịch vụ bản đồ phản hồi quá thời gian cho phép.",
    GeoFailure.Connection => "Không thể kết nối dịch vụ bản đồ.",
    GeoFailure.Http => "Dịch vụ bản đồ trả về lỗi HTTP.",
    GeoFailure.InvalidResponse => "Dịch vụ bản đồ trả về dữ liệu không hợp lệ.",
    GeoFailure.ServiceAreaUnavailable => "Chưa có dữ liệu ranh giới vùng phục vụ hợp lệ. Không thể xác minh điểm trong hoặc ngoài vùng.",
    _ => "Lỗi dịch vụ bản đồ."
})
{
    public GeoFailure Failure { get; } = failure;
}
