> Cập nhật 29/10/2026: LOG-25 đã gom thành **một migration** `20261029_120001_LOG-25_manual_quotation_and_contracts.sql`, chưa áp dụng. Các đề xuất/trạng thái cũ bên dưới là lịch sử, không phải bằng chứng nghiệm thu. Theo chỉ đạo mới nhất không provisioning hoặc chạy PostgreSQL. Xem [manifest hiện hành](log25-migration-manifest.md).

# LOG-25 Part 1 — thiết kế A/B và đề xuất C

> Business sources updated 2026-10-23: whole VND per-line rounding, final prices, snapshotted 30% deposit rounded to VND, 48h from first recorded successful contract email. These supersede older conflicting proposals below. Source audit delivered separately outside the repository.
> New whole-VND/C-alignment migrations are review-only; no PostgreSQL or SQL has been executed.


> Update 2026-10-23: C approved and implemented as review-only migrations.
> Latest C implementation, coordination and acceptance gates: [KAN-50 handoff](log25-kan50-implementation-handoff.md).
> Earlier pending-C statements below are historical; deposit integration remains unimplemented.


Ngày 22/10/2026. A/B đã được người dùng duyệt triển khai/tạo migration review; C và
contract Khiêm chưa duyệt. Vẫn không có quyền chạy SQL. Phần ghi “đề xuất/chờ A/B” phía
dưới là lịch sử trước xác nhận. Hiện trạng: [triển khai A/B](log25-part1-current-status.md).
Branch kiểm tra: feature/LOG-25-quotation. Giữ giao diện và thay đổi hiện có.
Quyết định nghiệp vụ đã xác nhận trong log25-part1-test-guide.md giữ nguyên.

## 1. Phạm vi xin duyệt một lần

| Mục | Đề nghị duyệt | Không nằm trong đề nghị |
|---|---|---|
| A — KAN-52 | Hai bảng riêng: quotation_email_outbox và quotation_email_attempts; worker, publish/resend, token và trang phản hồi | Không đổi enum/schema/token xác minh LOG-20, SMTP hoặc chữ ký IEmailSender |
| B — Command | Tận dụng idempotency_requests cho create/publish/resend, transaction cùng dữ liệu nghiệp vụ | Không xây bảng idempotency song song; không lưu token trong response cache |
| C — KAN-50 | Triển khai nền hợp đồng/version/snapshot/document set/metadata và test schema bên dưới | Không lập hợp đồng, xuất PDF, upload/ký/từ chối hoặc email hợp đồng trong UI/API Part 1 |
| D — Điểm nối Khiêm | Hoàn thiện tài liệu contract và adapter boundary, giữ chữ ký thật đang chờ Khiêm/leader cung cấp | Không phát hành interface/DTO phỏng đoán thay contract chung |

Nếu C hoặc D chưa thể duyệt, phải ghi rõ KAN-50 còn thiếu AC; không gọi toàn bộ Part 1 hoàn tất.

## 2. A — Outbox riêng cho báo giá

### Bảng quotation_email_outbox

- id bigint identity PK; quotation_id bigint FK quotations RESTRICT.
- token_id bigint FK email_action_tokens RESTRICT; email_delivery_log_id bigint FK email_delivery_logs RESTRICT.
- command_id bigint FK idempotency_requests RESTRICT, UNIQUE: một command enqueue một email.
- kind varchar(10) CHECK INITIAL/RESEND.
- state varchar(12) CHECK PENDING/PROCESSING/SENT/FAILED/UNKNOWN/CANCELLED.
- protected_payload text NOT NULL: envelope mã hóa bằng ASP.NET Data Protection, purpose riêng
  LOG25.QuotationEmail.v1; chứa recipient, subject, HTML snapshot, raw token để resend cùng link.
  Không trả envelope/token ra API admin hoặc log. Giữ hash token trong email_action_tokens.
- payload_version smallint, created_at, available_at timestamptz; attempt_count int >=0;
  claimed_by uuid NULL, lease_until timestamptz NULL; completed_at NULL; error_code varchar(80) NULL.
- UNIQUE partial quotation_id WHERE kind=INITIAL; UNIQUE partial quotation_id WHERE
  state IN (PENDING,PROCESSING): chặn hai đợt gửi đồng thời cùng phiên bản.
- INDEX(state,available_at) phục vụ claim; INDEX(quotation_id,created_at).
- CHECK token/log/quotation cùng ngữ cảnh bằng trigger riêng trên outbox:
  scope=QUOTATION, related_entity_id=quotation_id, token.email_delivery_log_id=log_id,
  email type QUOTATION; recipient của token và payload phải được service đối chiếu.
- Trigger riêng cấm đổi quotation/token/log/kind/payload sau insert; state chỉ chuyển theo
  máy trạng thái được kiểm tại service và CHECK thời điểm/lease. Không cascade xóa lịch sử.

### Bảng quotation_email_attempts

- id bigint identity; outbox_id FK RESTRICT; attempt_number int >0;
  UNIQUE(outbox_id,attempt_number); worker_id uuid; started_at, completed_at NULL;
  outcome CHECK PROCESSING/SENT/FAILED/UNKNOWN; error_code varchar(80) NULL.
- Claim và tạo attempt trong cùng transaction; ghi intent trước khi gọi IEmailSender.
- Không lưu exception thô hoặc body email; mã lỗi an toàn cho UI và correlation cho log.
- Lưu lịch sử các lần thử, không ghi đè thành công cũ bằng lần thử mới.

### Phát hành và khóa dữ liệu

POST /api/quotations/{id}/send: Admin, RowVersion + Idempotency-Key bắt buộc.
Khóa theo thứ tự Request → quotation (theo ID) → token/outbox; mọi publisher và reply
phải theo cùng thứ tự. Kiểm quyền, request NORMAL/APPROVED/chưa xóa, DRAFT, hạn server,
ít nhất một dòng, tính lại tổng dương và chưa có ACCEPTED cùng Request.
Trong một transaction: đổi bản SENT cũ chưa có phản hồi thành SUPERSEDED;
bản đã có phản hồi giữ nguyên lịch sử; bản mới thành SENT; tạo email log PENDING,
token scope QUOTATION và outbox INITIAL; hoàn tất idempotency. Commit trước SMTP.
Quyền phản hồi cũ kiểm bằng phiên bản đã phát hành mới hơn, không chỉ status cũ.
Token ngẫu nhiên 32 byte, base64url; hash SHA-256 có namespace riêng; expiry=valid_until.
Không sửa thời hạn hoặc version khi send/resend.

sent_at báo giá đề nghị là thời điểm xác nhận gửi thành công đầu tiên; SENT là phát hành.
SQL tham chiếu hiện không bắt SENT có sent_at; protect_sent_quotation bảo vệ nội dung
nhưng cho phép cập nhật sent_at. Không cần đổi CHECK cho phần này; không dùng sent_at giả
hoặc thay nghĩa sent_at hợp đồng. Worker cập nhật
sent_at bằng SQL guard đã rà, không sửa nội dung bản SENT.

### Worker, resend và kết quả không xác định

- Claim bằng FOR UPDATE SKIP LOCKED, lease 2 phút; timeout gửi tối đa 60 giây.
  Không giữ transaction DB trong lúc SMTP. Trước gửi kiểm phiên bản/hạn/phản hồi;
  outbox chưa gửi không còn hợp lệ chuyển CANCELLED.
- IEmailSender hoàn tất bình thường: attempt/outbox SENT; email log SENT, sent_at hợp lệ.
- Lỗi chắc chắn trước gọi sender (ví dụ không giải mã được, địa chỉ sai): FAILED.
  SMTP từ chối rõ ràng có thể FAILED sau phân loại exception chính xác.
- Timeout/mất kết nối/crash sau ghi intent, hoặc sender ném lỗi không chứng minh chưa
  gửi: UNKNOWN. Service chung hiện có DisconnectAsync sau SendAsync, nên exception
  lúc disconnect cũng UNKNOWN; không kết luận FAILED khi email có thể đã gửi.
- Lease PROCESSING hết hạn chuyển UNKNOWN, không tự gửi lại. Không hứa exactly-once SMTP.
- UNKNOWN hiển thị cảnh báo rõ; Admin có thể chủ động resend sau xác nhận nguy cơ trùng.
  Mỗi resend là command mới nhưng dùng cùng token/nội dung, không tạo version mới.
- Không tự retry SMTP ở Part 1. Retry DB trước khi gọi sender được phép nếu chưa có
  side effect và tuân thủ idempotency. Resend được chủ động khi FAILED/SENT/UNKNOWN,
  còn hạn, không superseded và chưa phản hồi; không enqueue khi đang PENDING/PROCESSING.
- SMTP đang thực hiện không thể thu hồi khi một bản mới được phát hành. Email cũ vẫn
  có thể tới hộp thư; POST phản hồi bắt buộc kiểm bản mới nên link cũ không quyết định được.
- EmailDeliveryStatus chung không có UNKNOWN: giữ log PENDING khi chưa xác định,
  UI báo giá đọc outbox làm nguồn trạng thái thực; không đổi enum hoặc suy diễn PENDING
  thành đã gửi. LOG-20 tiếp tục dùng log như cũ.

Data Protection không đổi SMTP, nhưng cần keyring bền vững; nhiều instance phải chia sẻ
keyring và application name. Máy triển khai phải giữ key qua restart; chưa sửa cấu hình
hoặc tạo keyring. Không giải mã được thì fail rõ, không tạo token mới để che lỗi.
Public base URL phải là HTTPS origin do operator cho phép, không lấy Host header tùy ý.
Nếu chưa có nguồn config phù hợp, trình key và giá trị mẫu riêng; không tự đổi config.

### Trang phản hồi

GET public /quotation-response?token=... chỉ đọc, encode HTML, no-store/no-referrer,
không dùng analytics/ảnh ngoài làm rò token; không hiển thị email đầy đủ hoặc ID nội bộ.
POST có antiforgery, decision và lý do; email lấy từ token, không nhận email client.
Khóa Request → quotation → token, kiểm scope/hash/expiry/phiên bản đã phát hành mới hơn;
kiểm ACCEPTED khác cùng Request. Lưu quotation_responses + status + UsedAt/SelectedAction
trong một transaction. UNIQUE quotation_responses.quotation_id là guard cuối.
Replay token đúng + cùng decision trả kết quả đã lưu, kể cả sau khi hạn đã qua;
không tạo quyết định mới. Khác decision bị conflict. Replay không sửa lý do cũ.
Token hết hạn/bản cũ chưa có phản hồi không được quyết định. GET không tiêu thụ token.

## 3. B — Idempotency dùng bảng sẵn có

Actor + method + canonical path + key theo unique index hiện có. Hash DTO đã chuẩn hóa
bằng SHA-256, gồm RowVersion ở command sửa/phát hành. Key trùng payload khác →409.
Processing →409 đang xử lý; completed →replay status/body an toàn đã lưu.
Transaction tạo record và dữ liệu nghiệp vụ cùng commit; rollback không để command giả.
TTL 30 ngày chỉ áp dụng khả năng replay nguyên response body. Không xóa row/key/hash/
completed_at/status code sau TTL, không xem key hết hạn là command mới. Sau TTL trả
410 kết quả replay đã hết hạn (hoặc 409 payload khác), không thực thi lại. Chỉ được dọn
response_body theo policy được duyệt; chưa thêm cleanup job. Không đổi enum/schema
idempotency chung. Không tự reclaim PROCESSING chỉ vì LockedUntil hết hạn; đối chiếu
transaction/aggregate trước, nếu chưa xác định thì báo conflict để xử lý.
Không tự xóa record hoặc mở rộng cron của module khác. Mỗi thao tác người dùng mới có key
mới; retry giữ key. Không dùng email hoặc token thô trong path/key/hash log.

## 4. C — Nền KAN-50 xin duyệt cụ thể

1. Bỏ UNIQUE contracts.quotation_id, EF WithMany; giữ FK, unique mã và
   (request_id,version_number). Không đổi contract_id, payment/token/audit FK cũ.
2. Thêm current_contracts: request_id PK/FK transport_requests, contract_id UNIQUE/FK contracts;
   UNIQUE contracts(request_id,contract_id) + composite FK bảo đảm đúng Request.
   Một pointer/Request là DB guard một hợp đồng hiện hành, tránh cờ current mặc định
   làm dữ liệu cũ bị nhận nhầm. Không backfill pointer tự động; báo audit cần chọn bản cũ.
3. contract_snapshots: contract_id PK/FK, schema_version int>0, payload jsonb object,
   frozen_at/by nullable. Snapshot gồm các bên/điểm/lô/liên kết/giá/điều khoản/cọc;
   trường pháp lý chưa có phải báo thiếu khi Part 2 tạo, không bịa giá trị. Dữ liệu cũ
   không tạo snapshot giả. Trigger frozen cấm UPDATE/DELETE, kể cả liên kết.
4. contract_document_sets: id PK, contract_id FK, purpose CHECK
   EXPORTED_FOR_SIGNATURE/SIGNED_EVIDENCE, created_at/by, frozen_at/by nullable;
   UNIQUE(id,contract_id). contract_document_files: id PK, set_id + contract_id
   composite FK, storage_key UNIQUE, original_name, content_type, byte_length>0,
   sha256 (64 hex), uploaded_at/by. Trigger bộ frozen cấm thêm/sửa/xóa/relink file.
   Nhiều file/bộ; không lưu credential/path máy. Chưa triển khai upload/storage/package.
5. contract_signing_records: id, contract_id, evidence_set_id, recorded_by/at,
   completed_signing_at; composite FK đúng phiên bản và trigger purpose SIGNED_EVIDENCE,
   bộ frozen có file trước khi ghi nhận; unique contract_id cho một record hoàn tất.
   contract_pdf_exports: id, contract_id, document_file_id, exported_at/by; trigger/FK
   đúng phiên bản và purpose EXPORTED_FOR_SIGNATURE. Có thể nhiều lần xuất, không sửa
   sent_at. accepted_at vẫn là lúc hoàn tất ký, không đổi dữ liệu cũ.
6. Metadata từ chối: bổ sung recorded_by nullable vào contract_responses nếu thiếu;
   dùng customer_comment/responded_at sẵn có khi đúng nghĩa; không nhân đôi lý do/thời gian.
   Khiêm/leader phải xác nhận actor nội bộ so với khách phản hồi trước khi phát hành DTO.
7. Audit tận dụng bảng hiện có, events theo contract_id/version/correlation; command
   idempotency dùng cơ chế B. Không sửa ACTIVE để chỉnh báo giá.

Các bảng nền trên chưa có chức năng ghi từ UI/API Part 1. Có fixture/test schema riêng
để chứng minh nhiều phiên bản, pointer, composite FK và frozen guard. Không phát hành
DTO Khiêm chưa duyệt. Tài liệu snapshot là versioned schema; legal fields còn thiếu
không chặn báo giá nhưng chặn nghiệm thu đầy đủ contract chung KAN-50.

## 5. Migration manifest dự kiến, chưa tạo

| Mã/suffix | Nội dung | Phụ thuộc |
|---|---|---|
| KAN-52_quotation_outbox | Outbox/attempt/guard riêng báo giá | Baseline quotations/email_action_tokens/email_delivery_logs/idempotency_requests |
| KAN-50_contract_version_foundation | Bỏ unique quotation, pointer đúng Request | Baseline contracts và audit dữ liệu cũ |
| KAN-50_contract_documents | Snapshot/bộ file/metadata/frozen guard | Migration nền version và tài khoản/contract_responses hiện có |

Timestamp thật duy nhất chỉ cấp sau duyệt; tên yyyyMMdd_HHmmss_<MaTask>_<suffix>.sql,
không BEGIN/COMMIT transaction. Không sửa legacy/SQL nguồn, không tự áp dụng.
Nullable pricing và CHECK round đã duyệt vẫn là các migration độc lập hiện có.
Rollback outbox chỉ khi không có jobs/token liên quan cần giữ; không tự xóa lịch sử.
Rollback unique quotation chỉ khi không có nhiều contract cùng quotation; nếu có phải
dừng, không xóa bản. Rollback bảng tài liệu/current chỉ khi không làm mất dữ liệu hoặc
được duyệt phương án lưu trữ riêng. Chưa cam kết rollback tự động phá dữ liệu.

File chung dự kiến sửa: DbContext/DI (đăng ký entity và service riêng), mapping Contract
(WithMany/index), Domain Contract nếu thêm navigation; project test/schema manifest.
Không sửa CustomerService, SmtpEmailSender, IEmailSender, enum/email schema LOG-20.
LOG-20 dùng sender trong CustomerService; chạy hồi quy DTO/token/trang GET/POST xác minh
với fake sender, thêm PG test luồng Customer khi test DB riêng được cấp phép.

## 6. Đối chiếu AC và bằng chứng cần có

| Task/AC | Hiện có | Còn phải chứng minh |
|---|---|---|
| KAN-50 schema/entity nhất quán | Nullable pricing, CHECK round/mapping và unit schema | Migration mới/upgrade thật trên PostgreSQL |
| Một current, nhiều version, giữ lịch sử | Thiết kế, chưa implementation | Hai writer, unique pointer/FK, payment/token/audit cũ không đổi |
| Evidence đúng version/bất biến | Thiết kế, chưa implementation | Composite FK, frozen insert/update/delete/relink, không fake dữ liệu cũ |
| KAN-51 tạo/sửa/mở lại/tổng server | API/WPF/unit/HTTP mock đã có | Lưu thật, đổi dòng/thứ tự, rollback/cấp mã/version đồng thời |
| KAN-51 trạng thái/quyền/RowVersion | Guard/API authorization và test sẵn có | Concurrent SQL writers và stale version thật |
| KAN-51 giữ nội dung khi lỗi | WPF mock/offscreen | Desktop tương tác, save failure, cửa sổ nhỏ/scaling |
| KAN-52 ba nhánh phản hồi | DTO/template/guard | Public API, antiforgery, transaction, replay/concurrency PostgreSQL |
| GET chỉ đọc, sai/hết hạn/bản cũ | Chưa endpoint | GET nhiều lần không đổi DB; invalid/expired/superseded không POST thành công |
| Email lỗi không tạo version, retry rõ | Thiết kế outbox | Fake sender fail/timeout/disconnect/crash; cùng token; worker restart |

## 7. PostgreSQL: chuẩn bị, không tự chạy

- Chỉ nhận LOGISTICS_LOG25_TEST_DATABASE từ operator; không đọc appsettings hoặc User
  Secrets làm fallback. Không in connection string. Không tạo/đổi Docker hoặc connection.
- Tên DB bắt buộc test_log25_<suffix>; kiểm current_database() đúng trước mọi DDL/DML;
  tài khoản chỉ có quyền DB test. Người dùng xác nhận DB riêng rỗng/được phép reset.
- Fixture schema/migration manifest ngoài database/migrations; không tự quét *.sql vì
  không có script rollback nullable PricingRule. Hai đường test: baseline sạch + approved migrations, và nâng cấp
  từ baseline có fixture dữ liệu cũ. Không dùng DB ứng dụng làm mẫu sao chép.
- Mọi sender được thay fake và worker chỉ xử lý DB test; không dựa môi trường SMTP thật.
- Tests phải opt-in; thiếu biến thì báo chưa chạy, không coi skip là pass. Không tự chạy
  migration/test SQL trong lượt đề xuất này. Sau duyệt cần quyền rõ để thực thi SQL
  chỉ trên DB test riêng; quyền tạo file migration không đồng nghĩa quyền thực thi.
- Đã chuẩn bị QuotationTestDatabaseGuard và test thuần: không mở kết nối, kiểm tên DB,
  không fallback cấu hình ứng dụng, từ chối multiplexing và kiểm identity sau kết nối.
  Chưa có fixture thực thi PostgreSQL; helper này chưa chứng minh DB đã an toàn hoặc
  schema đã áp dụng. Lượt HTTP/guard/LOG-20 liên quan: 42 đạt, 0 lỗi, 0 skip ngày 22/10.
- Test ưu tiên: round midpoint/overflow, seq/version cạnh tranh, stale RowVersion,
  publish vs accept vs publish, atomic rollback, SKIP LOCKED nhiều worker, lease crash,
  token replay, reject/revise reason, snapshot cũ/relational guards/frozen evidence.

## 8. Làm rõ bổ sung theo yêu cầu review

- Lease/SMTP timeout là mặc định cấu hình được, lần lượt 2 phút/60 giây; validate lease
  lớn hơn timeout cộng thời gian hoàn tất DB. Không đổi config file trong lượt đề xuất.
- Bổ sung claim_generation bigint >=0 vào outbox, tăng khi cấp/hủy quyền claim.
  Mọi complete/heartbeat dùng CAS theo id/state/claimed_by/generation/lease chưa hết.
  Worker cũ mất quyền không được sửa outbox/log/token/quotation. Lease hết chuyển UNKNOWN
  và thu hồi generation; không đưa job cũ về PENDING. Kết quả SMTP đến muộn chỉ ghi nhận
  audit theo attempt, không ghi đè UNKNOWN hay kết quả của command resend mới.
- Token trỏ email log ban đầu; các outbox resend cùng token dùng log gốc đó, không đổi
  token.EmailDeliveryLogId. Log chung đã SENT không bị hạ FAILED/PENDING do resend;
  outbox/attempt là nguồn kết quả từng lần gửi. Không ép log chung biểu diễn UNKNOWN.
- Current pointer chỉ bảo đảm tối đa một hiện hành; trigger cấm chuyển pointer khỏi
  ACTIVE bằng luồng báo giá. Dữ liệu cũ không có pointer phải được audit và chốt trước
  bật chức năng hợp đồng; không mặc định coi không có pointer là chưa có ACTIVE.
- Các FK actor mới tới accounts dùng RESTRICT; metadata actor/time đi thành cặp.
  Trigger frozen bảo vệ cả đường UPDATE cha, con và DELETE, kiểm bộ file không rỗng
  lúc freeze. Không cho unfroze; quyền DB ứng dụng không được bypass trigger.

## 9. Cách xác nhận một lần

Xin xác nhận A/B/C (hoặc nêu mục loại trừ), các tham số đề xuất: lease 2 phút,
timeout 60 giây, TTL idempotency 30 ngày, resend UNKNOWN có cảnh báo, replay cùng quyết
định sau hạn trả kết quả cũ. Đồng thời cung cấp/chốt chữ ký Khiêm và legal snapshot
nếu muốn nghiệm thu toàn bộ KAN-50 thay vì chỉ phần báo giá.
Quyền chạy PostgreSQL test riêng và môi trường test cần xác nhận riêng với DB cụ thể;
không gửi secret vào chat. Không commit/push/merge.
