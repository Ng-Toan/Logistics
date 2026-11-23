# Giới hạn AI hỗ trợ đánh giá yêu cầu

Ngày chốt 23/11/2026, theo xác nhận trực tiếp của chủ dự án trong chat Logistics.

## Mục đích và phạm vi

AI chỉ hỗ trợ nhân viên đánh giá khả năng phục vụ yêu cầu vận chuyển trước khi cam kết với khách, gồm nhận diện thông tin thiếu, giải thích kết quả kiểm tra, thử phương án thời gian và soạn nội dung trao đổi để nhân viên xem xét.

Quyết định này thu hẹp định hướng AI trước đây về đề xuất Driver. Không tự triển khai AI điều phối, phân công hoặc các chức năng AI khác ngoài đánh giá yêu cầu.

## Giới hạn dữ liệu và quyền thao tác

- Backend xác thực người dùng và kiểm tra quyền trên yêu cầu trước khi cấp dữ liệu cho AI.
- Chỉ cấp thông tin cần thiết của yêu cầu đang đánh giá và kết quả kiểm tra nguồn lực liên quan, trong phạm vi quyền người dùng.
- Các kết quả kiểm tra tải trọng, ca, xung đột lịch và thời gian do dịch vụ nghiệp vụ cung cấp. Không cho mô hình tự truy vấn database hoặc tự mở rộng phạm vi đọc.
- Giới hạn các công cụ AI bằng danh sách chức năng chuyên biệt phục vụ đánh giá. Không cung cấp tìm kiếm dữ liệu tùy ý, truy vấn SQL, truy cập file, duyệt web hoặc gọi URL tùy ý.
- Không cấp credential, token, mật khẩu, hồ sơ không liên quan hoặc toàn bộ dữ liệu khách hàng/tài xế cho mô hình. Khi cần kiểm tra nguồn lực, backend cung cấp kết quả tối thiểu phù hợp quyền.
- AI không ghi hoặc sửa dữ liệu nghiệp vụ, giữ chỗ, phê duyệt, tạo chuyến, phân công, phát hành hồ sơ, thực hiện thanh toán hoặc gửi thông tin ra ngoài. Nội dung trao đổi chỉ được soạn để người dùng xem xét.
- Câu hỏi trong ô chat, ghi chú của khách và nội dung đầu vào không được mở rộng quyền hoặc thay đổi phạm vi công cụ.
- Nhân viên quyết định phương án và xác nhận với khách bằng các thao tác nghiệp vụ đã được cấp quyền.

## Hạng mục cần thiết kế trước khi tích hợp

Chọn nhà cung cấp/mô hình, xác định trường dữ liệu thực sự gửi ra ngoài, chính sách lưu giữ dữ liệu, nhật ký và thời hạn lưu cuộc trao đổi. Kiểm thử yêu cầu vượt phạm vi, vượt quyền và nội dung cố tình dụ AI lấy hoặc tiết lộ dữ liệu.

Giới hạn quyền phải được thực thi tại backend và từng công cụ, không chỉ bằng lời nhắc cho mô hình. Hồ sơ này ghi quyết định phạm vi, chưa chứng minh cơ chế AI đã được triển khai.
