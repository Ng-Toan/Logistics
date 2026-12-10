using System.Net;

namespace Logistics.Admin.Wpf.Services;

public sealed record AiErrorPresentation(string Code, string Message, bool Retry)
{
    public static AiErrorPresentation ForStatus(HttpStatusCode status) => (int)status switch
    {
        400 => ForCode("Validation"), 401 => ForCode("SessionExpired"), 403 => ForCode("Forbidden"),
        404 => ForCode("NotFound"), 409 => ForCode("Conflict"), 429 => ForCode("ProviderRateLimited"), _ => ForCode("AssistantUnavailable")
    };
    public static AiErrorPresentation ForCode(string? code) => code switch
    {
        "Validation" => new("Validation", "Thông tin chưa hợp lệ. Kiểm tra nội dung hoặc tải lại bản hiện hành.", false),
        "SessionExpired" => new("SessionExpired", "Phiên đăng nhập đã hết hạn. Đăng nhập lại để tiếp tục.", false),
        "Forbidden" => new("Forbidden", "Bạn không có quyền thực hiện thao tác này.", false),
        "NotFound" => new("NotFound", "Không tìm thấy hội thoại hoặc dữ liệu trong ngữ cảnh này.", false),
        "RequestSourceChanged" => new("RequestSourceChanged", "Hồ sơ đã đổi trong lúc phân tích. Hãy tính lại theo dữ kiện hiện hành.", true),
        "Conflict" => new("Conflict", "Dữ liệu hoặc phiên bản đã đổi. Đọc lại hội thoại trước khi tiếp tục.", false),
        "ProviderRateLimited" => new("ProviderRateLimited", "Gemini đang giới hạn tốc độ hoặc lượt dùng. Chờ thời gian được thông báo rồi thử lại.", true),
        "ProviderQuota" => new("ProviderQuota", "Dịch vụ AI trả giới hạn sử dụng. Kiểm tra hạn mức được cấp trước khi thử lại.", true),
        "Timeout" or "ProviderTimeout" => new("Timeout", "Chờ phản hồi quá lâu. Kiểm tra trạng thái rồi thử lại.", true),
        "Network" => new("Network", "Mất kết nối. Nội dung vẫn được giữ; kiểm tra trạng thái trước khi thử lại.", true),
        "Cancelled" or "Interrupted" => new("Interrupted", "Lượt trao đổi bị gián đoạn. Đọc lại kết quả trước khi tiếp tục.", true),
        "ToolLimit" => new("ToolLimit", "Lượt này đã đạt giới hạn gọi công cụ. Xem kết quả hiện có trước khi tiếp tục.", false),
        "ModelCallLimit" => new("ModelCallLimit", "AI chưa kết thúc trong số vòng xử lý cho phép. Xem thẻ hiện có hoặc làm rõ bước cần tiếp tục.", false),
        "ContextLimit" => new("ContextLimit", "Lịch sử và dữ kiện của lượt vượt dung lượng xử lý. Bạn có thể mở cuộc trao đổi mới với mục tiêu cụ thể.", false),
        "ProviderOutputLimit" => new("ProviderOutputLimit", "Phản hồi Gemini vượt giới hạn kích thước nhận. Kết quả chưa được sử dụng.", false),
        "ToolOutputLimit" => new("ToolOutputLimit", "Kết quả công cụ quá lớn. Thu hẹp phạm vi tra cứu trước khi tiếp tục.", false),
        "NoProgress" => new("NoProgress", "Chưa có dữ kiện mới để công cụ thực hiện tiếp. Bạn bổ sung thông tin hoặc điều chỉnh mục tiêu nhé.", false),
        "IncompleteModelOutput" => new("IncompleteModelOutput", "Gemini chưa hoàn tất phản hồi. Dữ kiện vẫn được giữ; có thể kiểm tra trạng thái và thử lại lượt này.", true),
        "InvalidModelOutput" => new("InvalidModelOutput", "Gemini trả phản hồi không hợp lệ. Kết quả chưa được sử dụng.", false),
        "ProviderUnavailable" => new("ProviderUnavailable", "Dịch vụ AI tạm thời chưa sẵn sàng. Bạn có thể thử lại sau.", true),
        _ => new("AssistantUnavailable", "Chưa nhận được kết quả. Nội dung được giữ; kiểm tra trạng thái hoặc thử lại sau.", true)
    };
}
