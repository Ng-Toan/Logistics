# Phân công trực tiếp cho tài xế nội bộ

Ngày chốt 23/11/2026. Mã task LOG-29 theo xác nhận trực tiếp của chủ dự án.

## Quyết định

- Bỏ hoàn toàn trạng thái sẵn sàng do tài xế hoặc Admin bật/tắt, các bộ lọc, API và điều kiện READY/NOT_READY.
- Bỏ cơ chế gửi offer rồi tài xế chấp nhận/từ chối, countdown và hết hạn phản hồi.
- Admin phân công trực tiếp; tài xế xem công việc được giao, không cần chấp thuận để phân công có hiệu lực.
- Vẫn kiểm tài khoản, việc làm, giấy phép, loại xe, tải trọng/thể tích, ca đã công bố bao phủ chuyến và xung đột phân công. Có ca không tự động chứng minh tài xế có thể nhận chuyến.
- Giữ lịch sử phân công và dữ liệu lịch sử cũ; không sửa migration đã phát hành hoặc xóa lịch sử chỉ để gỡ cơ chế cũ.
- Không thay đổi chấp thuận báo giá/hợp đồng của khách hàng, điều kiện hợp đồng/cọc trước tạo chuyến hoặc workflow ký.

Quyết định này thay nội dung readiness và offer ở file 01 mục 3–4 của bộ bàn giao 11/11 và những quyết định trước có cùng phạm vi. Không thay nguyên tắc AI chỉ hỗ trợ đánh giá trước hợp đồng.

## Giới hạn

Chính sách ca khi thay tài xế giữa chuyến và bàn giao sau khởi hành vẫn cần chốt như hồ sơ hiện hành. Việc bỏ offer không cấp quyền bỏ kiểm tra ca, xung đột hoặc sự cố/bàn giao khi thay giữa chuyến.

Hồ sơ ghi quyết định đã chốt, không tự chứng minh việc triển khai hay kiểm thử đã hoàn tất.
