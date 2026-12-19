# LOG-25 — trạng thái source hiện tại (01/11/2026)

Tên file giữ để không làm hỏng liên kết cũ; phạm vi đã mở từ Part 1 sang KAN-50–56.
Các quyết định nguồn: task tổng, hai tài liệu leader 20/10 và xác nhận trong chat.

## Đã có source

- Báo giá thủ công: đọc/lọc/phân trang/nháp/sửa/revision; tiền nguyên VND,
  round từng dòng AwayFromZero, không chiết khấu hoặc cộng thêm VAT.
- Phát hành SENT + token + outbox cùng transaction; phản hồi GET chỉ đọc, POST CSRF,
  idempotency và khóa giữa phát hành/phản hồi. SMTP ngoài transaction, Unknown không tự retry.
- Hợp đồng: DTO/API/service/WPF thật thay dữ liệu demo; snapshot, cọc, draft/revision,
  PDF cố định, bằng chứng, ghi nhận ký/từ chối, audit và email job.
- Email hợp đồng: giữ template/recipient/file manifest đã mã hóa, link cố định, QR,
  đính kèm nguyên bytes, retry 1/5/15 phút, lease/fencing, journal/recovery và resend email.
- Interface Khiêm hiện là **đề xuất**, production dùng adapter unavailable; chưa tích hợp thật.

## Migration

Một file tổng hợp đã được người sở hữu áp vào DB phát triển local riêng ngày 30/10/2026; xem [manifest chuẩn](log25-migration-manifest.md).
Không có rollback/seed/fixture trong manifest tiến, không sửa baseline/legacy.

## Giới hạn và bằng chứng

Cập nhật ngày 01/11/2026; phân biệt nguồn bằng chứng:

| Kiểm tra tự động chạy lại khi bàn giao | Pass | Fail | Skip |
|---|---:|---:|---:|
| Unit LOG-25 và hồi quy Customer/Auth | 253 | 0 | 0 |
| WPF mock/offscreen và Customer client | 94 | 0 | 0 |
| HTTP/TestServer/InMemory và các test được chọn | 81 | 0 | 19 |

19 test Customer cần PostgreSQL riêng bị skip, không tính là Pass. API/WPF build thành công;
git diff --check và git diff --cached --check đạt (cảnh báo LF/CRLF không phải lỗi whitespace).
Không dùng số test của báo cáo cũ cộng thêm vào tổng mới. Log/build output và báo cáo nằm ngoài repo.

## Test tay được người sở hữu xác nhận

- Báo giá: tạo/sửa/lưu/mở lại, tiền nguyên VND và làm tròn từng dòng.
- QUO-000005: gửi SMTP thật đến hộp thư test (vào Spam); mở trang phản hồi,
  chấp nhận và thấy trạng thái cập nhật trong WPF. Chưa chứng minh khả năng vào Inbox ổn định.
- Hợp đồng: lưu/mở lại nháp, mẫu PDF tiếng Việt mới, upload bằng chứng kiểm thử,
  ghi nhận ACTIVE, mở lại giữ dữ liệu và khóa chỉnh sửa.
- Revision giữ giá: bản v1 SUPERSEDED; CON-000004 v2 DRAFT sửa/lưu/mở lại giữ nội dung.
- CON-000004 v2 chuyển REJECTED. Người sở hữu xác nhận đã hoàn tất các phần test tay khả thi;
  chưa có biên bản riêng cho mọi ca biên, không tự gán Pass cho ca không có bằng chứng.

## Chưa kiểm chứng / bị chặn

- Interface Khiêm chưa thống nhất/tích hợp implementation thật; DI dùng adapter unavailable.
- Email hợp đồng thật kèm bộ bằng chứng cố định và link/QR cọc chưa nghiệm thu end-to-end.
  Worker email hợp đồng tắt trong phiên SMTP báo giá. SMTP báo giá đạt không chứng minh phần này đạt.
- Chưa chạy bộ PostgreSQL transaction/constraint/concurrency/rollback, DB mới và upgrade fixture.
  Áp migration local và test tay không thay thế những bài kiểm chứng này.
- Chưa chứng minh đầy đủ restart nhiều worker, lease/fencing, Unknown và SMTP-success/DB-ack recovery.
- Cần Khiêm nối get/create link theo contractId ACTIVE và read trạng thái cọc; dùng chung sent_at,
  deposit_due_at (48 giờ từ lần gửi email hợp đồng thành công đầu, resend không gia hạn/rotate).
  Hai bên rà guard ACTIVE và chuyển trạng thái hết hạn trước tích hợp payment.
- Cleanup idempotency ngoài repo cần được xác nhận không làm command đã hoàn tất chạy lại.

Có thể bàn giao để review/phối hợp, chưa kết luận toàn bộ KAN-50–56/task cha hoàn tất.
Bản ghi này không cấp quyền chạy SQL, gửi email, đổi cấu hình hoặc xuất bản Git.