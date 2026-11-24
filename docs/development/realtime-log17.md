# Realtime GPS và phân công trực tiếp

Từ quyết định LOG-29 ngày 23/11/2026, readiness và offer nhận/từ chối đã ngừng sử dụng. Áp dụng migration bằng runner theo hướng dẫn persistence; không chỉ nạp hai migration LOG-17 cũ. Xem [quyết định phân công trực tiếp](../decisions/2026-11-23-direct-driver-assignment.md).

## Chuẩn bị

1. Chạy PostgreSQL từ `deploy/docker/compose.yml` và cấu hình User Secrets của API theo `docs/development/authentication.md`.
   Nếu database đã được tạo trước LOG-17, chạy **một lần** cả `database/migrations/20261006_log17_gps_realtime_outbox.sql` và `database/migrations/20261006_log17_offer_realtime_outbox.sql` trên database đó trước khi khởi động API. Hai script chỉ tạo bảng/index hàng đợi, không xóa dữ liệu. Với Docker volume mới, Compose tự nạp chúng sau schema tham chiếu. Không xóa volume cũ để áp dụng migration.
   Từ Git Bash tại thư mục gốc repo, ví dụ **chỉ cho database test riêng** `test_log17_realtime`:

   ```bash
   docker exec -i logistics-postgres psql -v ON_ERROR_STOP=1 -U postgres -d test_log17_realtime < database/migrations/20261006_log17_gps_realtime_outbox.sql
   docker exec -i logistics-postgres psql -v ON_ERROR_STOP=1 -U postgres -d test_log17_realtime < database/migrations/20261006_log17_offer_realtime_outbox.sql
   ```

   Hai lệnh chỉ nạp migration vào database test được nêu bằng `-d`; `ON_ERROR_STOP` dừng nếu SQL lỗi. Xác nhận tên database trước khi chạy.
2. Cần một tài khoản Admin đã đổi mật khẩu tạm, một tài khoản Driver đã đổi mật khẩu tạm, và một Trip có `trip_assignments.is_current = true` cho Driver đó. LOG-17 không tạo Driver, Trip hoặc offer; dùng dữ liệu hợp lệ từ workflow nghiệp vụ của nhóm. Không sửa `trips.current_driver_id` trực tiếp để giả lập phân công.
3. Khởi chạy API bằng profile `https` (`https://localhost:7202`, thêm HTTP5265), rồi Driver Web và Admin WPF theo [cấu hình local thống nhất](local-development.md). WPF và Driver Web gọi API HTTPS trực tiếp để giữ Bearer token. Driver Web dùng SignalR JavaScript 10.0.11 được lưu trong `wwwroot/lib/signalr`; không cần CDN khi chạy.

## Kiểm tra hai client

1. Đăng nhập Admin WPF, mở **Theo dõi trực tiếp**, nhập TripId thật rồi chọn **Theo dõi**. Màn hình hiển thị snapshot gồm trạng thái Trip và vị trí GPS cuối.
2. Đăng nhập Driver Web, chọn cùng TripId trong danh sách chuyến hiện hành, bấm **Theo dõi chuyến**. Trạng thái kết nối phải hiện **Đã kết nối**.
3. Bấm **Gửi tọa độ mô phỏng** hoặc **Lấy GPS trình duyệt và gửi**. WPF phải cập nhật tọa độ và log ngay, không cần tải lại. Mỗi lần gửi hợp lệ tạo một dòng mới trong `gps_locations`; dữ liệu cũ được giữ nguyên.
   Cùng transaction lưu một dòng `gps_realtime_outbox`. API trả lời sau commit; worker phát GPS sau đó. Nếu phát lỗi, dòng outbox được giữ để thử lại (2, 4, 8... tối đa 60 giây). Nếu server dừng sau khi phát nhưng trước khi đánh dấu hoàn tất, event có thể được phát lại; hai UI dùng `locationId` để bỏ qua bản trùng. Đây là bảo đảm xử lý *ít nhất một lần* ở server, không phải SignalR chuyển phát đúng một lần.
4. Bấm **Phát trạng thái demo** trong Development. Cả hai client nhận `TripStatusUpdated` có nhãn demo. Lệnh này chỉ phát trạng thái đang lưu, không sửa `Trip.Status`.
5. Ngắt mạng hoặc dừng API rồi khởi động lại. Hai client phải báo mất kết nối, tự thử lại, join lại group và tải snapshot mới nhất. Các sự kiện bị lỡ được bù bằng snapshot, không phải phát lại từng event.
6. Với hai Trip và hai Driver đã được phân công riêng, Driver A không được join hoặc gửi GPS cho Trip B; WPF đang theo dõi Trip A không nhận event từ Trip B. `RealtimeConnectionTests` chạy hai kết nối Driver và hai kết nối Admin trên TestServer để kiểm tra cách ly nhóm và JWT. Test này dùng service chuyến giả; vẫn cần hai Trip/Driver trong PostgreSQL test riêng để kiểm chứng phân quyền với dữ liệu thật.

## Giới hạn LOG-17

- Backend có API Admin `POST /api/assignment-offers` (TripId, DriverId) và API Driver `POST /api/assignment-offers/{offerId}/accept`. Khi tạo offer, Backend kiểm tra tài khoản, Driver, xe, bằng lái, ca PUBLISHED, tải trọng, thời gian chuyến và xung đột; offer PENDING và Trip AWAITING_DRIVER_RESPONSE được lưu cùng transaction. Driver chấp nhận khi còn hạn và còn hợp lệ; trigger DB đồng bộ `current_driver_id` từ phân công. Worker chuyển offer PENDING quá hạn thành EXPIRED, trả Trip về WAITING_ASSIGNMENT và ghi hàng đợi event trong cùng transaction. Worker chỉ phát `NewAssignmentReceived`/`AssignmentExpired` sau commit tới group riêng của tài khoản Driver; lỗi gửi được retry. Đây là API Backend tối thiểu, chưa có màn hình điều phối.
- Chưa có ETA, bản đồ đầy đủ, tuyến đường hoặc cảnh báo trễ/mất GPS kéo dài. Tần suất GPS và ngưỡng STALE/OFFLINE cần được chốt và cấu hình ở task tương ứng.
- Driver Web giữ access/refresh token trong bộ nhớ tab; tải lại trang thì đăng nhập lại. Không ghi token vào file hay `localStorage`.
- SignalR không tự phát lại event trong lúc client mất kết nối. Client join lại và nhận snapshot từ database.
- GPS và thông báo phân công trực tiếp có outbox riêng. Sự kiện DriverAssigned có assignmentId để nhận biết bản trùng, không có hạn phản hồi. Tải lại danh sách công việc để khôi phục dữ liệu khi mất kết nối.
- Nếu không có client đang theo dõi lúc worker phát, SignalR không lưu hàng đợi riêng cho client; snapshot sau reconnect khôi phục vị trí cuối. Toàn bộ lịch sử GPS vẫn ở `gps_locations`.

## Kiểm tra tự động

```powershell
dotnet restore Logistics.sln
dotnet build Logistics.sln --no-restore --verbosity minimal
dotnet test Logistics.sln --no-build --no-restore --verbosity minimal
git diff --check
```

Các test PostgreSQL có sẵn chỉ chạy khi `LOGISTICS_TEST_DATABASE` trỏ tới database thử riêng theo `docs/development/persistence.md`; không dùng database local chứa dữ liệu dự án.
Database thử cũng cần chạy migration LOG-17 trước khi test mapping. Kiểm thử thực tế cần: dừng API sau một lần gửi GPS, khởi động lại và xác nhận dòng outbox chưa phát được xử lý; ép lỗi phát, xác nhận `attempt_count` tăng và một `gps_location_id` chỉ có một dòng outbox; mở hai Trip khác nhau để xác nhận không rò event.
