# LOG-23 — hợp đồng API lịch làm việc

## Kỳ lịch và quyền

- Một kỳ là một tuần, từ thứ Hai đến Chủ nhật theo `Asia/Ho_Chi_Minh`.
- Chỉ Admin dùng các API `api/work-schedules`. Driver chỉ dùng `GET api/driver/me/work-schedules/week` với access token của chính mình. Không nhận DriverId từ Driver Web.
- Tạo DRAFT phải gửi ít nhất một mục `SHIFT` có Driver. Việc tạo header, các mục và audit nằm trong một transaction; lỗi ở bất kỳ mục nào sẽ rollback toàn bộ.
- Chỉ công bố trước 00:00 thứ Hai đầu tuần theo giờ Việt Nam. Driver không thấy DRAFT.
- Không có API thu hồi lịch. Lịch PUBLISHED được sửa trực tiếp nếu mục chưa bắt đầu và không làm chuyến đang được phân công mất ca bao phủ. Admin xử lý chuyến bị ảnh hưởng trước.
- Không xếp ca Chủ nhật hoặc tối thứ Bảy. PostgreSQL và Backend kiểm tra trùng khoảng, nghỉ tối thiểu 12 giờ, tối đa 48 giờ/tuần, giờ ca cố định và kỳ lịch.

## API Admin

| Method | Path | Mục đích |
|---|---|---|
| GET | `/api/work-schedules/week?date=yyyy-MM-dd` | Lấy lịch tuần chứa ngày được chọn; trả cả DRAFT và PUBLISHED |
| POST | `/api/work-schedules` | Tạo DRAFT cùng danh sách entries không rỗng |
| POST | `/api/work-schedules/{scheduleId}/entries` | Thêm một phân ca hoặc khoảng nghỉ |
| PUT | `/api/work-schedules/{scheduleId}/entries/{entryId}` | Sửa một mục, cần `rowVersion` hiện tại |
| DELETE | `/api/work-schedules/{scheduleId}/entries/{entryId}` | Xóa một mục, cần version hiện tại trong body |
| POST | `/api/work-schedules/{scheduleId}/publish` | Công bố trước tuần bắt đầu, cần `rowVersion` của header |
| POST | `/api/work-schedules/day-offs` | Ghi ngày nghỉ lễ trọn ngày cho một hoặc tất cả Driver chưa nghỉ việc; tự chia qua các tuần đã có lịch |

`POST /api/work-schedules`:

```json
{
  "weekStart": "2030-01-07",
  "entries": [
    {
      "driverId": 1,
      "entryType": "SHIFT",
      "shiftType": "MORNING",
      "startAt": "2030-01-07T06:00:00+07:00",
      "endAt": "2030-01-07T14:00:00+07:00",
      "note": null
    }
  ]
}
```

`entryType` là `SHIFT`, `LEAVE`, hoặc `DAY_OFF`. `shiftType` của `SHIFT` là `MORNING`, `AFTERNOON`, hoặc `NIGHT`; hai loại nghỉ phải gửi `shiftType: null`. Backend và PostgreSQL kiểm tra ngày giờ. Với `POST .../entries`, body là `{ "entry": { ... }, "reason": "..." }`. Với `PUT`, body là `{ "rowVersion": 0, "entry": { ... }, "reason": "..." }`. Với `DELETE`, body là `{ "rowVersion": 0, "reason": "..." }`. Khi lịch đã `PUBLISHED`, `reason` bắt buộc từ 1 đến 500 ký tự sau khi bỏ khoảng trắng và được lưu vào audit. Với `DRAFT`, có thể bỏ `reason`. Body của `publish` là `{ "rowVersion": 0 }`. Mọi thao tác thành công trả `WorkScheduleWeekResponse` mới nhất như GET tuần.

`DAY_OFF` phải là ngày nghỉ trọn ngày theo giờ Việt Nam, từ `00:00` ngày đầu đến `23:59:59.999999` ngày cuối trong cùng kỳ tuần. WPF dùng nút **Thêm ngày nghỉ lễ** để chọn một Driver hoặc tất cả Driver chưa nghỉ việc, rồi chọn dải ngày. API nhận:

```json
{
  "startDate": "2030-01-13",
  "endDate": "2030-01-15",
  "driverId": null,
  "allDrivers": true,
  "holidayName": "Ngày nghỉ lễ",
  "reason": "Ngày nghỉ lễ"
}
```

Khi chọn một Driver, gửi `allDrivers: false` và `driverId` của người đó. API chia dải ngày theo tuần, yêu cầu từng tuần đã có lịch hợp lệ, và ghi tất cả mục trong một transaction. Thiếu lịch tuần, trùng ca/khoảng nghỉ hoặc thiếu `reason` khi có lịch `PUBLISHED` thì toàn bộ thao tác thất bại; hệ thống không tự tạo lịch hay tự xóa ca/chuyến. Response gồm `createdEntries` và `weekStarts`. Trường hợp cả tuần nghỉ lễ nhưng chưa thể tạo lịch có ca làm việc vẫn giữ quy tắc nháp không rỗng đã chốt.

`shiftType` của ca làm việc chỉ nhận tên `MORNING`, `AFTERNOON` hoặc `NIGHT`; mã số như `"1"` không hợp lệ. Mỗi lần thêm ngày nghỉ lễ được chọn tối đa 31 ngày, tính cả ngày đầu và ngày cuối.

## API Driver Web cho Khiêm

`GET /api/driver/me/work-schedules/week?date=2030-01-07`

- Bắt buộc access token role `Driver` đã đổi mật khẩu tạm. AccountId lấy từ token, tra Driver tương ứng trong PostgreSQL.
- Nếu tuần chưa có lịch PUBLISHED, trả `schedule: null`, `entries: []`. Không trả bản nháp.
- Nếu đã công bố, `entries` chỉ gồm các mục của Driver đang đăng nhập. Driver khác không được xem qua API này.
- `date` có thể bỏ qua để lấy tuần hiện tại theo giờ Việt Nam.
- Ví dụ response:

```json
{
  "weekStart": "2030-01-07",
  "weekEnd": "2030-01-13",
  "schedule": {
    "id": 10,
    "scheduleCode": "SCH20300107",
    "status": "PUBLISHED",
    "publishedAt": "2030-01-05T08:00:00Z",
    "rowVersion": 1
  },
  "entries": [
    {
      "id": 40,
      "driverId": 1,
      "driverCode": "DRV000001",
      "driverName": "Tài xế A",
      "entryType": "SHIFT",
      "shiftType": "MORNING",
      "startAt": "2030-01-06T23:00:00Z",
      "endAt": "2030-01-07T07:00:00Z",
      "note": null,
      "rowVersion": 0
    }
  ]
}
```

Thời điểm trong response dùng ISO 8601; Web chuyển sang `Asia/Ho_Chi_Minh` khi hiển thị. Không cho Web gửi ID Driver hoặc đổi lịch.

## Database và triển khai

Migration `database/migrations/20261017_log23_weekly_schedule.sql` kiểm tra dữ liệu cũ rồi thêm ràng buộc tuần đầy đủ và unique `period_start`. Script đã chạy thành công trên `test_logistics_week1` và được áp dụng thủ công vào `LogisticsDB` Docker local ngày 18/10/2026 theo yêu cầu của Minh. Sau khi áp dụng, lịch hiện có vẫn còn nguyên và cả constraint lẫn unique index đều hợp lệ. Các database khác của thành viên cần áp dụng migration riêng trước khi dùng API ghi lịch.

API trả 400 cho đầu vào sai, 401/403 cho xác thực/quyền, 404 cho ID không tồn tại, 409 cho version/trùng kỳ và 422 cho vi phạm nghiệp vụ. Lỗi bảo vệ chuyến từ PostgreSQL `P1282` được chuyển thành 422 với hướng dẫn xử lý chuyến trước.
