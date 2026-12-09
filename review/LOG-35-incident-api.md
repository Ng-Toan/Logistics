# LOG-35 Quản lý báo cáo sự cố

Driver và Admin dùng API `api/incidents` với access token. Backend xác thực tài khoản đang hoạt động, kiểm tra quyền và ràng buộc chuyến. Admin có thể tạo báo cáo cho tài xế đang thực hiện chuyến. Người tạo và tài xế liên quan được ghi riêng. Danh sách của Driver chỉ gồm hồ sơ liên quan đến tài xế đó hoặc hồ sơ lịch sử do tài xế tạo.

## Luồng và trạng thái

- `GET /api/incidents` trả về các báo cáo người dùng được phép xem.
- `GET /api/incidents/{id}` trả về chi tiết, cập nhật và danh sách ảnh.
- `POST /api/incidents` tạo báo cáo `Open` cho chuyến đang thực hiện. `requestId` là UUID do client tạo cho một lần gửi và phải giữ nguyên khi kiểm tra lại kết quả chưa rõ.
- `POST /api/incidents/{id}/accept` chỉ cho Admin chuyển `Open` sang `InProgress`, gửi `rowVersion`.
- `POST /api/incidents/{id}/updates` thêm thông tin vào báo cáo chưa đóng. Gửi `rowVersion`, `description` và UUID `requestId`.
- `POST /api/incidents/{id}/resolve` chỉ cho Admin chuyển `InProgress` sang `Resolved`. Gửi `rowVersion` và `resolution` không rỗng.
- `POST /api/incidents/{id}/attachments` tải ảnh `file`; `GET /api/incidents/{id}/attachments/{fileId}` đọc ảnh theo quyền của hồ sơ.

Nếu chuyến đã có báo cáo chưa đóng, API tạo báo cáo trả về xung đột để client hiển thị hồ sơ liên quan. Người dùng có thể xác nhận tạo sự cố khác với `confirmAdditional: true`. Backend không tự gộp các hồ sơ. Thao tác với `rowVersion` cũ trả về xung đột và yêu cầu tải lại. Cùng một `requestId` và nội dung khi gửi lại không tạo thêm báo cáo hoặc cập nhật.

## Dữ liệu tạo báo cáo

`tripId`, `type`, `description`, `continuation` và `requestId` là bắt buộc. Các giá trị `type` cho báo cáo mới gồm `TRAFFIC`, `VEHICLE_BREAKDOWN`, `ACCIDENT`, `STOP_ISSUE`, `OTHER`. `DELIVERY_FAILED` vẫn được đọc cho hồ sơ lịch sử. `STOP_ISSUE` yêu cầu `tripStopId` thuộc chuyến. `continuation` gồm `CAN_CONTINUE`, `CANNOT_CONTINUE`, `UNKNOWN`. `ACCIDENT` yêu cầu `injuries` là `YES`, `NO` hoặc `UNKNOWN`.

Vị trí tùy chọn gồm `latitude`, `longitude`, `locationRecordedAt`. Nếu gửi một trường vị trí, phải gửi đủ ba trường hợp lệ. Ảnh JPG/PNG được kiểm tra nội dung, tối đa 5.000.000 byte mỗi ảnh và 10 ảnh hoặc tổng 10.000.000 byte mỗi hồ sơ. Cấu hình `TripExecutionStorage:RootPath` cần trỏ đến thư mục riêng tư đã tồn tại, nằm ngoài repository và `wwwroot`.

Schema cũ yêu cầu `severity`; báo cáo mới tạm lưu `MEDIUM` để thỏa ràng buộc. Giao diện không coi giá trị đó là đánh giá thực tế của Admin. Cần trưởng nhóm xem xét cách biểu diễn mức độ chưa được đánh giá nếu hệ thống sau này sử dụng trường này.

## Phạm vi

Trao đổi xử lý diễn ra ngoài hệ thống. Việc báo hoặc đóng sự cố không đổi giờ, kết quả hàng, phân công hay trạng thái chuyến. Chức năng thay xe, thay tài xế, bàn giao tại hiện trường và xử lý giao thất bại không nằm trong thay đổi này. Không có lời nhắc thời gian tại điểm.

Migration tiến `20261208_185244_LOG_35_incident_reporting.sql` thêm mã mới, thông tin liên quan và bảng cập nhật, giữ mã `DELIVERY_FAILED`. Chạy migration theo runner và quy trình của nhóm sau khi được duyệt. Chưa áp dụng vào database ứng dụng trong quá trình phát triển LOG-35.

## Kiểm thử

Kiểm thử PostgreSQL dùng fixture `Log31PostgreSql` trên database `test_log31_execution` tại cổng 55431. Fixture xóa và tạo lại schema trong database test, vì vậy chỉ chạy trên container được tạo riêng cho kiểm thử. Không trỏ fixture vào database ứng dụng.

Chạy nhóm kiểm thử `IncidentManagementTests.cs` với `LOGISTICS_LOG31_DISPOSABLE=1`. Chạy riêng `IncidentDatabaseWorkflowTests` trong project WPF với cả `LOGISTICS_LOG31_DISPOSABLE=1` và `LOGISTICS_LOG35_WPF_DISPOSABLE=1`. Không chạy hai nhóm đồng thời trên cùng fixture vì cả hai đều tạo lại schema.

Kiểm thử liên thông đăng nhập Driver Web, gửi báo cáo qua proxy và API vào PostgreSQL, tiếp nhận và đóng bằng WPF qua API, sau đó đọc kết quả lại từ Driver Web. Kiểm thử UI trình duyệt với dữ liệu giả lập kiểm tra riêng form và validation điểm dừng.
