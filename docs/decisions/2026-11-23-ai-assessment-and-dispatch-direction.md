# Chốt hướng AI đánh giá yêu cầu và điều phối theo quy tắc

Ngày chốt 23/11/2026. Chủ dự án xác nhận trực tiếp “chốt hướng mới nhé” sau khi so sánh hai hướng trong chat Logistics.

## Hướng đã chọn

- AI tập trung hỗ trợ nhân viên đánh giá khả năng phục vụ yêu cầu trước khi chốt dịch vụ/hợp đồng với khách.
- Chức năng hỗ trợ gồm nhận diện thông tin thiếu, giải thích kết quả kiểm tra từ backend, thử phương án thời gian và soạn nội dung trao đổi để nhân viên xem xét.
- Điều phối sau hợp đồng và điều kiện cọc tiếp tục là chức năng nghiệp vụ. Hệ thống lọc tài xế theo quy tắc như loại xe, tải trọng/thể tích, ca làm, trạng thái sẵn sàng và xung đột lịch.
- Admin xem kết quả, chọn tài xế và gửi phân công. Backend kiểm lại các điều kiện ở đường ghi và khi nhận offer theo workflow hiện hành.
- Thay định hướng AI xếp hạng/đề xuất tài xế ở bước điều phối bằng hướng AI hỗ trợ đánh giá yêu cầu nêu trên.
- Bộ tính toán và kiểm tra nghiệp vụ cung cấp kết quả cho AI. AI giải thích dữ liệu, các giả định và giới hạn của phương án; không tự bảo đảm lịch phục vụ.

## Giới hạn và nội dung cần nghiên cứu tiếp

Áp dụng giới hạn quyền và dữ liệu trong 2026-11-23-ai-assessment-scope.md.

Chưa chốt cơ chế giữ chỗ nguồn lực trước hợp đồng, thời hạn giữ chỗ, tham số chờ/bốc dỡ/dự phòng, cách cam kết thời gian trong hợp đồng hoặc nhà cung cấp AI. Không suy ra các chính sách này từ việc chọn hướng mới.

Tên “Điều phối” đã được đề xuất thay “Điều phối thông minh”. Việc sửa tên và triển khai giao diện/source cần task thực hiện tương ứng.

Hồ sơ ghi định hướng đã chốt, chưa thực hiện thay đổi source, database hoặc giao diện trong lượt xác nhận này.
