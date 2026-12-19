# LOG-21 validation matrix (trước triển khai bổ sung)

Nguồn SQL: database/reference/logistics_schema_reference.sql, request_stops (4965),
cargo_lots (3867), transport_requests (5228), các trigger liên kết/Customer/row_version.
Tài liệu leader ở Downloads cũ hiện không tồn tại; quy tắc chat đã chốt: khối lượng
là cả lô, số lượng numeric(14,3) được thập phân, mã theo ID backend, timezone UTC/Vietnam +7.
Không tự đặt giới hạn text, yêu cầu thời gian dự kiến hoặc yêu cầu thể tích khi SQL cho null.

| Trường/thao tác | Quy tắc nguồn chuẩn | Backend hiện tại/bổ sung | WPF | Test |
|---|---|---|---|---|
| Customer | tồn tại, active, email_verified_at (trigger kể cả Draft) | khóa và kiểm mỗi lần lưu/gửi | lựa chọn eligible, kiểm lại API | policy; PostgreSQL opt-in |
| ContactName | varchar(150), NOT NULL | trim, required 150 | validate DTO | boundary/null/whitespace |
| Phone | varchar(20), SQL regex +? 9–15 digits | trim trước validate; cùng regex SQL | DTO | invalid/boundary |
| Address | text, btrim length >=5 | trim, required >=5, không tự đặt max | DTO | whitespace/short |
| Coordinates | numeric(9,6), NOT NULL, lat±90/lon±180 | required, bounds, 6 decimals; không default | invariant parse; dấu phẩy bị báo lỗi | bounds/precision |
| StopKey/order | key nonempty unique; SQL sequence>0 unique(Request,seq) | graph validation, ID ownership | Guid riêng; reorder giữ key | graph/reorder |
| StopType | PICKUP/DELIVERY SQL | exact choices, used-stop trigger | lựa chọn theo nhóm | wrong type/link |
| Time window | pair nullable, end>start theo DTO hiện có | cùng kiểm pair/end | Vietnam +7 → UTC | missing/equal/reversed |
| Requested times | SQL nullable, chưa thấy constraint thứ tự | giữ nullable; không thêm quy tắc chưa chốt | yyyy-MM-dd HH:mm | chưa chốt yêu cầu chéo |
| CargoName/Unit | varchar200/30 NOT NULL | trim, required, max; không thêm regex unit | DTO | max/max+1/whitespace |
| Quantity/Weight | numeric14,3 >0 | positive/max/3dp; quantity fractional allowed | invariant no thousands | negative/0/overflow/precision |
| Volume | numeric14,3 NULL or>0 | null khác0 | blank→null | null/zero |
| DeclaredValue | numeric18,2 NULL or>=0 | max/2dp | blank→null | null/0/negative/max |
| CargoCode | varchar30 unique(Request,code) | backend sinh LOT+ID, client không nhập | readonly | PostgreSQL |
| Links | same Request, đúng loại, different stops | ClientKey + persisted ownership + SQL | Combo SelectedValue key, no CurrentItem sync | graph/map tests |
| Draft empty | totals default0, no minimum children SQL | cho phép aggregate rỗng, entered rows valid | lưu nháp | empty valid |
| Submit | task: Draft→PendingReview, đủ lấy/giao/lô/Map | bổ sung backend locks/version/receipt persisted | lưu trước rồi submit cùng snapshot | state/SQL opt-in |
| Map | task: explicit confirm, cancel no apply | signed acknowledgement + timestamp migration riêng | wrong/stale result rejection | contract/receipt |
| Service area | existing true/false/null distinction | recompute, null→503, outside→warning | API text | geo existing/submit |
| RowVersion | bigint>=0, update trigger | required/update/submit, lock root | không nhập | stale/concurrent PostgreSQL |
| Transaction | aggregate atomic READ COMMITTED | save/read before commit, dispose rollback | giữ input khi lỗi | PostgreSQL opt-in |
| Unknown outcome | không retry POST tự động | không có idempotency schema | khóa retry, yêu cầu reload | giới hạn ghi rõ |
| Permission | AdminOnly | từng route middleware | bearer session | HTTP policy tests |

Matrix là kế hoạch/evidence index, không phải tuyên bố mọi hàng đã được kiểm thử.
