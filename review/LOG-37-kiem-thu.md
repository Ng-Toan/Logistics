# Kiểm thử LOG-37

## Chạy bộ kiểm thử tự động

Từ thư mục gốc của repo, mở PowerShell trên máy có .NET SDK của dự án và PostgreSQL 18.

```powershell
.\tests\Run-Log37Tests.ps1
```

Nếu PostgreSQL 18 cài ở vị trí khác, truyền đường dẫn thư mục `bin` của bản đó.

```powershell
.\tests\Run-Log37Tests.ps1 -PostgresBin 'D:\PostgreSQL\18\bin'
```

Script khởi động PostgreSQL riêng trên một cổng tạm, chạy các migration và tạo dữ liệu mẫu cho từng bài kiểm thử. Khi xong, script dừng tiến trình PostgreSQL và dọn dữ liệu tạm. User Secrets và cấu hình API của bạn được giữ nguyên. Bộ test dùng định tuyến giả lập và kiểm tra hàng đợi email trong PostgreSQL.

| Nhóm | Trường hợp |
|---|---|
| Báo giá theo dải | Van 900 kg có cước 180.000đ ở 5 km, 230.000đ khi vừa qua 5 km, 660.000đ ở 54 km, 780.000đ ở 62 km, 900.000đ ở 100 km và 972.000đ ở 108 km. |
| Tự điền phí | Tuyến 108 km có thêm một điểm dừng tính 972.000đ + 30.000đ = 1.002.000đ. Giá do client sửa bị thay bằng giá tính ở backend. |
| Điều kiện tính cước | Xe quá tải hoặc điểm chưa chốt vị trí bị chặn trước định tuyến. Kết quả tính cước hết hạn, bị sửa hoặc dựa trên bảng giá cũ bị từ chối khi lưu. |
| Phát hành | Thay bảng giá làm bản nháp cũ phải tính lại. Giá và tuyến của bản đã phát hành vẫn đọc được theo phiên bản đó. |
| Công và nghỉ | Một ca 8 giờ tại mức 50.000đ/giờ cho 400.000đ lương theo công. Nghỉ có lương giữ phần lương theo công của ca. Nghỉ không lương và nghỉ ca đêm đều không có tiền làm đêm cho thời gian nghỉ. |
| Ca đêm qua tháng | Ca 22:00 ngày 30/11 đến 06:00 ngày 01/12 chia 2 giờ và 6 giờ. Với mức 50.000đ/giờ và tỷ lệ đêm 30%, tiền làm đêm lần lượt là 30.000đ và 90.000đ. |
| Chốt và ghi đã trả | Cho phép lưu nháp khi thiếu công, chỉ chốt khi tháng đã kết thúc và có đủ xác nhận. Mở lại cần lý do. Phiếu đã trả giữ nguyên số tiền, gửi lại cùng một thao tác bổ sung chỉ ghi một khoản. |
| Lịch và mức lương | Chặn hai loại ca trong cùng tuần của một tài xế. Mức lương điều chỉnh sớm nhất áp dụng từ đầu tháng sau. |

## Bấm thử trên Admin WPF

Dùng API và Admin WPF trỏ đến **database phát triển riêng có hai migration LOG-37**. Script tự động ở trên dùng database tạm cho xUnit. Để bấm thử, dùng dữ liệu có sẵn trong database phát triển riêng của bạn hoặc chuẩn bị trước các điều kiện dưới đây.

### Bảng giá và báo giá

Chuẩn bị một loại xe đủ tải, một yêu cầu vận chuyển thường đã duyệt với khách hàng đang hoạt động và đã xác minh email. Yêu cầu cần đủ điểm lấy, điểm giao và vị trí đã xác nhận. API cần kết nối được dịch vụ định tuyến của dự án.

1. Vào **Bảng giá**, chọn lọc Van 900 kg. Nếu bảng giá đang trống, bấm **Thêm bảng giá** và nhập các mức `180000, 230000, 320000, 410000, 495000, 580000, 660000, 780000, 900000` theo thứ tự dải trên giao diện. Nhập phí dừng thêm `30000` và ngày hiệu lực hôm nay.
2. Vào **Báo giá → Tạo báo giá**. Chọn yêu cầu và nhóm xe rồi bấm **Tính cước**. Đối chiếu thứ tự điểm, km định tuyến, dòng **Cước chuyến** và dòng **Phụ phí điểm dừng thêm** nếu có. Một điểm lấy và một điểm giao đã nằm trong giá chuyến.
3. Bấm **Lưu nháp**, đóng rồi mở lại chi tiết. Kiểm tra tuyến, nhóm xe, số tiền từng dòng và tổng vẫn khớp. Với dữ liệu thật, tra theo số km mà màn hình trả về. Các mốc 54, 62 và 108 km đã được kiểm thử bằng tuyến giả lập.
4. Thử lại với một nhóm xe không đủ tải hoặc chưa có bảng giá hiệu lực. Giao diện báo lỗi và vẫn chưa thể lưu báo giá tự tính. Thử thao tác **Gửi báo giá** khi môi trường đã cấu hình địa chỉ nhận và kênh email kiểm thử.

### Bảng lương tài xế

Chuẩn bị một tài xế mẫu có ngày vào làm, lịch đã công bố và ca đã kết thúc. Để thử **Chốt lương**, chọn tháng đã kết thúc và có đủ các tuần đã công bố. Nếu database chưa có lịch lịch sử thích hợp, ca chốt lương và ca đêm qua tháng có sẵn trong bộ tự động.

1. Vào **Bảng lương tài xế**, chọn tháng và tài xế. Bấm **Thiết lập lương**, đặt mức đầu tiên `8800000` và tỷ lệ đêm `30` phần trăm. Bấm **Lập nháp**, nhập `176` giờ công chuẩn cho ví dụ này. Phiếu ở trạng thái **Bản nháp**.
2. Chọn một ca 8 giờ đã kết thúc, bấm **Xác nhận ca đã chọn** và để nguyên giờ làm theo lịch. Kiểm tra phần tăng thêm của phiếu là **400.000đ** cho ca ban ngày. Với ca đêm trọn 8 giờ trong cùng tháng, phần tăng thêm gồm **400.000đ** lương theo công và **120.000đ** tiền làm đêm.
3. Trên một ca mẫu, thử xóa hai mốc giờ làm, điền hai mốc **nghỉ hưởng lương** phủ trọn 8 giờ, nhập lý do và lưu. Ca đóng góp **400.000đ** lương theo công và **0đ** tiền làm đêm. Để thử nghỉ không lương, xóa cả hai cặp mốc giờ và lưu với lý do. Ca đóng góp **0đ**.
4. Khi còn ca chưa xác nhận, nút **Chốt lương** phải bị vô hiệu. Hoàn tất công để thử chốt, sau đó thử **Mở lại** với lý do. Chốt lại và bấm **Ghi nhận đã trả**. Tiếp theo, ghi **Trả bổ sung** 25.000đ và kiểm tra tab **Khoản trả bổ sung**. Tổng của phiếu đã trả giữ nguyên.
