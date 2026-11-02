# LOG-27: Tạo chuyến NORMAL trước phân công

## Phạm vi và điều kiện

- Chỉ tài khoản Admin đang hoạt động được gọi các API dưới đây.
- Yêu cầu phải là NORMAL, đã duyệt, chưa xóa, đang READY_FOR_DISPATCH, chưa có Trip.
- Khi tạo, service kiểm tra lại trạng thái READY_FOR_DISPATCH của yêu cầu trong transaction. Việc đưa yêu cầu tới trạng thái này thuộc module hợp đồng/thanh toán. Trigger PostgreSQL hiện có vẫn kiểm tra hợp đồng/cọc khi INSERT Trip; LOG-27 không thay đổi trigger.
- Chuyến tạo ra có trạng thái WAITING_ASSIGNMENT, chưa có Driver, offer hoặc phân công. Yêu cầu giữ READY_FOR_DISPATCH.
- Không có endpoint xóa hoặc hủy chuyến trong LOG-27.

## API Admin

| Method | Path | Mục đích |
|---|---|---|
| GET | /api/trips/eligible-requests | Danh sách yêu cầu đủ điều kiện để chọn |
| GET | /api/trips/eligible-requests/{requestId} | Xem trước yêu cầu, điểm dừng, lô hàng |
| POST | /api/trips | Tạo chuyến và TripStop theo manifest của yêu cầu |
| GET | /api/trips | Danh sách chuyến |
| GET | /api/trips/{id} | Chi tiết chuyến, điểm dừng, lô hàng |
| PUT | /api/trips/{id}/planned-time | Sửa giờ trước phân công |

### POST /api/trips

```json
{
  "requestId": 42,
  "plannedStartAt": "2026-11-02T08:00:00+07:00",
  "plannedEndAt": "2026-11-02T17:00:00+07:00",
  "confirmedCustomerContact": false,
  "customerContactNote": null
}
```

Khi giờ khách yêu cầu đã qua, cần `confirmedCustomerContact: true` và ghi chú liên hệ. API không sửa giờ trên yêu cầu hoặc hợp đồng.

### PUT /api/trips/{id}/planned-time

```json
{
  "plannedStartAt": "2026-11-02T09:00:00+07:00",
  "plannedEndAt": "2026-11-02T18:00:00+07:00",
  "rowVersion": 3
}
```

Chỉ cho phép khi chuyến vẫn WAITING_ASSIGNMENT, chưa có offer hoặc phân công, và `rowVersion` khớp. Client phải đọc lại chi tiết sau lỗi HTTP 409.

## Phản hồi và phối hợp

- POST thành công: HTTP 201, trả `TripDetailResponse`, có URL chi tiết trong Location.
- Dữ liệu không hợp lệ: 400; thiếu quyền: 401/403; không tìm thấy: 404; thay đổi đồng thời hoặc không còn đủ điều kiện: 409.
- Hợp đồng và xác minh cọc thuộc module Tess/Khiêm. LOG-27 chỉ đọc trạng thái READY_FOR_DISPATCH và không tự tính hay xác nhận lại thanh toán. Trigger hiện có còn chặn INSERT Trip nếu thiếu hợp đồng/cọc hợp lệ; dữ liệu test phải đáp ứng điều kiện này. Không gọi nhà cung cấp thanh toán khi tạo chuyến.
- LOG-27 không thêm migration hoặc sửa schema nền: Trip, TripStop, audit, unique `trips.request_id` và trigger đã tồn tại.

## Kiểm tra

```powershell
dotnet build Logistics.sln
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\Run-Log27Tests.ps1
```

Runner tạo PostgreSQL trong container riêng với database `test_log27_trip`, bootstrap schema hiện tại, chạy bài kiểm tra tạo chuyến/sửa giờ/chống trùng rồi xóa container thử. Không sử dụng database ứng dụng hoặc database dùng chung.

Các điều khoản thời gian trong hợp đồng hiện chưa có trường cấu trúc để backend tự so sánh với giờ chuyến. Admin cần đối chiếu bản hợp đồng trước khi xác nhận; trường hợp không khớp phải dừng và chuyển trưởng nhóm xử lý. Việc liên hệ lại khách khi giờ mong muốn đã qua không thay thế bước đối chiếu hợp đồng.

Preview/detail Trip không trả thông tin hợp đồng hoặc trạng thái cọc. DTO detail có canEditPlannedTime, suy ra từ trạng thái WAITING_ASSIGNMENT và chưa có Driver/offer/phân công; đây chỉ là chỉ báo UI, backend vẫn kiểm lại khi lưu. Form sửa giờ tải giờ và rowVersion từ cùng detail mới, khóa lưu khi chưa tải/tải lỗi/không đủ điều kiện. Sau 409 giữ input, yêu cầu người dùng chủ động tải lại chi tiết và kiểm tra trước khi lưu; không tự gửi lại với version mới.

SQLSTATE 55P03/40P01/40001 được nhận diện qua lớp bọc EF/Npgsql và trả 409, giữ inner exception để chẩn đoán. Không retry tự động. Lỗi đọc response sau commit không được coi là rollback thao tác ghi; trước khi thử tạo lại cần tải danh sách/chi tiết để kiểm tra kết quả.

Fixture hợp đồng/cọc chỉ dùng trong container test riêng để đáp ứng guard; không chứng minh thanh toán end-to-end. Luồng đó chờ PR Khiêm.
