using System.Globalization;
using System.Windows.Data;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public static class FulfillmentPresentation
{
    public static string Label(RequestFulfillment? value)=>value?.ExecutionProgressCode switch
    {
        "Completed"=>"Đã hoàn thành vận chuyển","NotStarted"=>"Chưa thực hiện",
        "Dispatched"=>"Đã điều phối","OutstandingCargo"=>"Đang thực hiện · Còn hàng chưa giao",
        "IncidentInterrupted"=>"Đang thực hiện · Gián đoạn do sự cố, chờ xử lý hàng/giao bổ sung",
        "RedeliveryInProgress"=>"Đang thực hiện · Đang giao bổ sung",
        "InProgress"=>"Đang thực hiện",_=>"Chưa xác định được tiến độ"
    };
    public static string Warning(RequestFulfillment? value)=>value is null?"Chưa có căn cứ tiến độ."
        :string.Join(" ",value.Issues.Select(Issue).Concat(value.NeedsStatusReconciliation?[HistoryWarning(value)]:Array.Empty<string>()));
    public static string HistoryWarning(RequestFulfillment value)=>value.Issues.Count>0||!value.RootStarted&&value.RootStatus is "IN_PROGRESS" or "COMPLETED"
        ?"Trạng thái lịch sử chưa khớp chứng cứ. Cần làm rõ dữ liệu thiếu/lệch; bước nâng cấp sẽ giữ nguyên hồ sơ chưa đủ căn cứ."
        :"Trạng thái lịch sử chưa đồng bộ. Người vận hành cần chạy bước nâng cấp dữ liệu theo lô theo hướng dẫn triển khai.";
    public static string Issue(string code)=>code switch
    {
        "InvalidRootChain"=>"Không truy được yêu cầu gốc hợp lệ.","InvalidRequestHistory"=>"Liên kết hoặc lịch sử thực hiện cần đối chiếu.",
        "InvalidCargoLineage" or "CrossFamilyCargo"=>"Quan hệ lô nguồn không nhất quán.",
        "WarehouseSourceNeedsReview"=>"Nguồn Kho hoặc số dư giữ chỗ cần đối chiếu.","UncollectedSourceNeedsReview"=>"Phân bổ phần chưa lấy cần đối chiếu.",
        "QuantityWeightEvidenceNeedsReview"=>"Thiếu hoặc lệch căn cứ số lượng/kg theo lô.","OperationalHistoryNeedsReview"=>"Thiếu căn cứ Admin hoàn tất vận hành.",
        "RootOutsideReadScope"=>"Hồ sơ gốc ngoài phạm vi được xem.",_=>"Chưa đủ căn cứ để xác nhận hoàn tất."
    };
    public static string Number(decimal value)=>value.ToString("0.###",CultureInfo.GetCultureInfo("vi-VN"));
    public static string Status(string? value)=>value switch
    {
        "DRAFT"=>"Nháp","READY_FOR_DISPATCH"=>"Sẵn sàng điều phối","DISPATCHED"=>"Đã điều phối","IN_PROGRESS"=>"Đang thực hiện",
        "COMPLETED"=>"Đã hoàn thành","CLOSED"=>"Đã đóng","CANCELLED"=>"Đã hủy","APPROVED"=>"Đã duyệt",
        "PENDING_REVIEW"=>"Chờ duyệt","REJECTED"=>"Đã từ chối",_=>value??"Chưa xác minh"
    };
    public static string TripStatus(string? value)=>value switch
    {
        "WAITING_ASSIGNMENT"=>"Chờ phân công","ASSIGNED"=>"Đã phân công","AWAITING_RECONCILIATION"=>"Chờ đối soát",
        "PAUSED"=>"Tạm dừng","FAILED"=>"Giao thất bại",null=>"Chưa có chuyến",_=>Status(value)
    };
}

public sealed class FulfillmentWarningConverter:IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture)=>FulfillmentPresentation.Warning(value as RequestFulfillment);
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}

public sealed class FulfillmentProgressConverter:IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture)=>FulfillmentPresentation.Label(value as RequestFulfillment);
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}
