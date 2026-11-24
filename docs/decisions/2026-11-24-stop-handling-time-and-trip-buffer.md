# Thời gian xử lý tại điểm và dự phòng chuyến

Ngày chốt 24/11/2026. Chủ dự án xác nhận “ok chốt đúng y rồi” đối với phương án dùng 20/30/40/60 phút theo khối lượng tại từng điểm, cộng 60 phút dự phòng một lần cho cả chuyến.

## Quy tắc đã chốt

- Dùng thời gian xử lý quy ước để lập kế hoạch, không coi đây là số liệu trung bình đã đo ngoài thực tế.
- Tính theo khối lượng dự kiến thực sự bốc hoặc dỡ tại từng điểm; không dùng tổng khối lượng cả yêu cầu cho mọi điểm.
- Chọn đầu trên của các khoảng trong bảng ảnh người dùng cung cấp:

| Khoảng khối lượng theo bảng nguồn | Thời gian tại một điểm |
|---|---:|
| Dưới 500 kg | 20 phút |
| Từ 500 kg đến 1 tấn | 30 phút |
| Từ 1 tấn đến 1,5 tấn | 40 phút |
| Từ 1,5 tấn đến 2,5 tấn | 60 phút |

- Chuyến nhiều điểm cộng thời gian xử lý của từng điểm. Cột tổng “2 đầu” trong ảnh chỉ minh họa trường hợp một điểm lấy và một điểm giao.
- Thêm cố định 60 phút dự phòng một lần cho cả chuyến.
- Khoảng thời gian chiếm lịch dự kiến bằng thời gian di chuyển cộng tổng thời gian xử lý tại các điểm cộng 60 phút dự phòng.
- Không cộng thêm một giờ dự phòng giữa hai chuyến nếu khoảng chiếm lịch của chuyến trước đã bao gồm giờ dự phòng đó.
- Vẫn tính riêng thời gian di chuyển nối tiếp từ điểm kết thúc chuyến trước đến điểm lấy của chuyến sau, nếu có; tránh tính trùng cùng một đoạn di chuyển.
- Kiểm loại xe, tải trọng và thể tích theo dữ liệu xe thực tế. Nhãn xe minh họa trong ảnh không thay thế điều kiện xe hợp lệ.

## Liên hệ với các quyết định trước

Quyết định này cụ thể hóa tham số thời gian xử lý và dự phòng còn mở trong hồ sơ ngày 23/11 và hồ sơ đánh giá thời gian trước hợp đồng ngày 24/11. Backend tính toán, AI giải thích kết quả trong phạm vi hỗ trợ đánh giá đã chốt. Thời gian vẫn là ước lượng, không phải bảo đảm tuyệt đối về thực tế.

Cách biểu diễn và cam kết thời gian trong hợp đồng tiếp tục để xét sau theo ý người dùng.

## Chi tiết cần làm rõ trước khi triển khai phần phụ thuộc

Bảng nguồn ghi các khoảng tiếp giáp tại 1 tấn và 1,5 tấn mà chưa quy định rõ đầu mút thuộc khoảng nào. Chưa chốt cách xử lý điểm có khối lượng bằng 0, khối lượng thiếu hoặc vượt 2,5 tấn. Không tự suy ra quy tắc cho các trường hợp này.

Hồ sơ chỉ ghi quyết định; chưa triển khai code, migration hoặc thay đổi database trong lượt này.
