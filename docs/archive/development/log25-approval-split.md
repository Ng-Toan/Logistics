> Cập nhật 29/10/2026: LOG-25 đã gom thành **một migration** `20261029_120001_LOG-25_manual_quotation_and_contracts.sql`, chưa áp dụng. Các đề xuất/trạng thái cũ bên dưới là lịch sử, không phải bằng chứng nghiệm thu. Theo chỉ đạo mới nhất không provisioning hoặc chạy PostgreSQL. Xem [manifest hiện hành](log25-migration-manifest.md).

# A/B/C — tách phạm vi duyệt LOG-25 Part 1

> Update 2026-10-23: C approved and implemented as review-only migrations.
> Latest C implementation, coordination and acceptance gates: [KAN-50 handoff](log25-kan50-implementation-handoff.md).
> Earlier pending-C statements below are historical; deposit integration remains unimplemented.


Ngày 22/10/2026. A/B đã được duyệt triển khai và tạo migration review; C chưa duyệt.
Danh sách cột/constraint: log25-part1-approval.md. Outbox migration đã tạo, chưa áp dụng.
Tiến độ thực tế: [triển khai A/B](log25-part1-current-status.md); không hỏi lại quyết định A/B.

| Phần | Schema đề xuất | Dữ liệu cũ | File dùng chung dự kiến | Rủi ro/điều kiện |
|---|---|---|---|---|
| A — Outbox gửi/resend | quotation_email_outbox, quotation_email_attempts; FK quote/token/log/command, unique INITIAL và active job, generation/lease; trigger ngữ cảnh và bất biến | Không sửa token/email LOG-20; không tự tạo outbox cho email cũ; giữ log SENT khi resend lỗi | DbContext/DI để đăng ký entity, worker, options; không sửa IEmailSender/SmtpEmailSender/EmailDeliveryStatus | SMTP không exactly-once; UNKNOWN không auto retry; keyring bền vững; worker cũ bị fencing; command_id FK phụ thuộc B |
| B — Command báo giá | Dùng bảng idempotency_requests và index sẵn có; chưa đề xuất cột/enum/bảng mới | Không đổi record module khác; expiry chỉ replay body, giữ key/hash/kết quả chống lặp; chưa tự cleanup | Entity/config hiện có chỉ đọc; service báo giá/DI thêm consumer riêng, không sửa policy chung | Chưa thấy cleanup/service sử dụng trong repo; operator phải xác nhận cron ngoài repo; không coi hết30 ngày là command mới |
| C — Nền hợp đồng | Bỏ unique contracts.quotation_id, WithMany; thêm current_contracts, contract_snapshots, document sets/files, signing records, PDF exports; recorded_by nullable cho contract_responses | Không chuyển payment/token/audit sang version mới; không tự chọn current/backfill snapshot/ký; thiếu pointer phải audit trước bật chức năng | Contract/ContractConfiguration, DbContext/DI và schema tests; contract Khiêm chưa tạo | Unique pointer bảo đảm tối đa một current; legal snapshot/actor chưa chốt; dữ liệu cũ ACTIVE cần quyết định; frozen guard/rollback phải PG thật |

## Nguyên tắc B không áp đặt cho public reply

Command Admin gắn actor đăng nhập + key/method/path. Public reply là capability token,
không account: kiểm scope/hash/quotation và unique response; giữ quyết định nghiệp vụ sau
khi replay cache30 ngày hết hạn. Không dùng account NULL của bảng chung làm danh tính tất
cả khách, không tạo contract Khiêm thay thế.

## Câu hỏi phối hợp gộp

1. Khiêm/leader: cung cấp interface/DTO thật cho lấy/tạo link cọc và đọc trạng thái cọc;
   tên method, contract ID/version, amount/currency, status/expiry, quyền, lỗi/idempotency.
2. Leader: chốt snapshot pháp lý bắt buộc và schema version; bản current dữ liệu cũ và
   trường hợp nhiều ACTIVE; actor từ chối là khách hay Admin ghi nhận; duyệt riêng C.
3. Người triển khai: xác nhận keyring/shared application name/backup, public HTTPS URL/path
   base; test DB riêng và quyền thực thi; email sink test không chứa khách thật; cron
   ngoài repo có xóa idempotency hết hạn không. Chưa sửa hoặc tạo cấu hình/môi trường.

## Phụ thuộc migration

- Nullable pricing và CHECK round đã có file duyệt riêng, chưa có bằng chứng áp dụng.
- B: chưa cần migration schema; cần duyệt policy giữ durable key và kiểm cleanup trước tích hợp.
- A: migration KAN-52 sau baseline quotations/token/log/idempotency; producer dùng B đã duyệt.
- C: KAN-50_contract_version_foundation sau baseline contracts; KAN-50_contract_documents
  sau nền version và accounts/contract_responses. Không phụ thuộc chức năng SMTP A.
- Chỉ cấp timestamp duy nhất theo database/AGENTS.md sau duyệt. Không sửa legacy/SQL nguồn.

Hướng dẫn PostgreSQL18 riêng, manifest/lệnh/cleanup và ma trận test chưa viết:
log25-postgresql-test-setup.md. Không coi preflight catalog hoặc InMemory là transaction test.
