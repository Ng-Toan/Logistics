> Cập nhật 29/10/2026: LOG-25 đã gom thành **một migration** `20261029_120001_LOG-25_manual_quotation_and_contracts.sql`, chưa áp dụng. Các đề xuất/trạng thái cũ bên dưới là lịch sử, không phải bằng chứng nghiệm thu. Theo chỉ đạo mới nhất không provisioning hoặc chạy PostgreSQL. Xem [manifest hiện hành](log25-migration-manifest.md).

# LOG-25 Part 1 — phối hợp và phạm vi tích hợp

> Update 2026-10-23: C approved and implemented as review-only migrations.
> Latest C implementation, coordination and acceptance gates: [KAN-50 handoff](log25-kan50-implementation-handoff.md).
> Earlier pending-C statements below are historical; deposit integration remains unimplemented.


> Hiện trạng mới nhất: [A/B đã duyệt và triển khai](log25-part1-current-status.md).
> Bảng cũ dưới đây phản ánh các lượt trước; C/contract Khiêm vẫn chờ duyệt, không hỏi lại A/B.

Gate mới nhất trên code A/B: 136 unit +31 WPF +64 HTTP/InMemory đạt, 0 fail/skip.
18 workflow PostgreSQL +1 preflight chỉ viết/biên dịch, không chạy. API/WPF build0 warning/error.

> Bổ sung mới nhất: [tách duyệt A/B/C](log25-approval-split.md) và
> [setup PostgreSQL18/test matrix](log25-postgresql-test-setup.md).

> Cập nhật tiếp theo cùng ngày: đã có QuotationPublicReplyService và DI production cho
> đọc/lưu phản hồi bằng bảng hiện có. Các đoạn lịch sử dưới nói “chưa adapter” mô tả
> lượt trước. Chưa có bằng chứng PostgreSQL transaction/concurrency và chưa có publisher
> tạo/gửi link thật; xem kết quả mới nhất cuối tài liệu.

Ngày 22/10/2026. Schema A/B/C chưa được duyệt cụ thể. Không tạo migration tương ứng.
Giữ quyết định đã chốt; chỉ chuẩn bị code/test độc lập và hướng dẫn setup.

## Bảng phối hợp

| Hạng mục | Cần ai | Thông tin/cấu hình chính xác cần cung cấp | File/interface liên quan | Chức năng bị chặn | Phần vẫn làm được |
|---|---|---|---|---|---|
| Link cọc/trạng thái cọc | Khiêm/leader | Chữ ký interface và DTO đã duyệt; contractId/version, amount/currency, status, expiry, quyền và idempotency/error codes | log25-kan50-design-proposal.md; chưa tạo interface Khiêm | Phát hành contract dùng chung/điểm nối thanh toán | DTO và validation báo giá, trang phản hồi token riêng |
| Snapshot pháp lý | Leader | Các bên, đại diện, mã số thuế, địa chỉ/liên hệ, điều khoản, cọc, tiền tệ; trường bắt buộc và schema version | log25-part1-approval.md mục C | Hoàn thiện snapshot contract | Thiết kế, mapping đề xuất, dữ liệu báo giá độc lập |
| Current dữ liệu cũ | Leader | Bản nào hiện hành mỗi Request; xử lý nhiều ACTIVE hoặc thiếu dữ liệu; thời điểm chuyển current | ContractConfiguration.cs; thiết kế current_contracts | Migration dữ liệu/current và nghiệm thu nền hợp đồng | Giữ lịch sử; không backfill giả |
| Người ghi nhận từ chối | Leader | Phân biệt Admin ghi nhận thay khách với khách tự phản hồi; actor có bắt buộc không | ContractResponse.cs; đề xuất recorded_by | DTO/metadata từ chối hợp đồng | Lý do phản hồi báo giá qua token |
| Schema A/B/C | Người dùng/leader | Duyệt bảng/cột/FK/index/CHECK/trigger trong log25-part1-approval.md | Outbox/mapping/DI/DbContext dự kiến; chưa tạo migration | Publisher, worker durable, nền tài liệu/contract | Interface báo giá, pure rules, trang và HTTP tests |
| Data Protection | Người dùng/người triển khai | Vị trí keyring bền vững, quyền OS chỉ service; bảo vệ key at rest; application name nhất quán; chia sẻ keyring nếu nhiều instance; backup/rotation | Outbox protected_payload dự kiến; chưa thêm options/config | Resend cùng token an toàn qua restart | Fake sender, rendering và test pure |
| URL phản hồi | Người dùng/người triển khai | Origin HTTPS công khai, path base/reverse proxy và chứng chỉ; URL cho phép, không lấy Host client | QuotationEmailTemplate.cs; QuotationPublicReplyController.cs | Link email hoạt động từ Internet | TestServer cục bộ với antiforgery thật |
| PostgreSQL test | Người dùng/người triển khai | DB riêng test_log25_<suffix>, account chỉ quyền DB đó; LOGISTICS_LOG25_TEST_DATABASE; quyền chạy schema/test trên DB riêng | QuotationTestDatabaseGuard.cs; fixture PG chưa triển khai | Bằng chứng transaction/constraint/concurrency và migration upgrade | Unit/HTTP InMemory; không fallback DB ứng dụng |
| Email test | Người dùng/người triển khai | Hộp thư/sink không có khách thật, địa chỉ nhận cho phép; xác nhận cách test riêng; không gửi credential qua chat | IEmailSender/SmtpEmailSender hiện có, sender fake trong tests | Kiểm chứng SMTP ngoài ứng dụng | Test fake fail/Unknown và template; chưa sửa SMTP |

## Hướng dẫn setup, chưa tự cấu hình

1. Không sửa SMTP/Docker/User Secrets để thử phần độc lập. Tests hiện dùng stub/fake.
2. Operator chuẩn bị riêng keyring bền vững và HTTPS origin; chưa có key cấu hình LOG-25
   chính thức trong code, không coi tên đề xuất là option đã hoạt động.
3. Operator cấp LOGISTICS_LOG25_TEST_DATABASE qua môi trường chạy test; không ghi/in secret.
   Guard yêu cầu tên đúng, không multiplexing/Search Path override; fixture phải kiểm
   current_database() trước DDL/DML. Guard không chứng minh permissions hay fixture đã có.
4. Chưa chạy SQL/migration dù trên DB test; cần xác nhận DB cụ thể và quyền thực thi.

## Idempotency đã khảo sát

Trong src/Backend hiện chỉ thấy entity/DbSet/mapping idempotency_requests, chưa thấy
service/worker cleanup hoặc nơi command sử dụng. SQL tham chiếu có table/constraint/index;
chưa thấy cleanup trong SQL repo. Không thể kết luận môi trường triển khai không có cron ngoài repo.
Trước triển khai phải xác nhận operator không có job ngoài repo xóa key hết hạn.

- Command Admin: actor đăng nhập + method/path/key; replay cache body 30 ngày theo đề xuất,
  giữ durable key/hash/kết quả, không tự thực thi lại khi hết hạn. Chưa nối production.
- Phản hồi công khai: không account; xác thực token server, scope QUOTATION và đúng quotation.
  quotation_responses UNIQUE quotation_id + token UsedAt/SelectedAction + khóa transaction
  là guard nghiệp vụ; không đưa tất cả anonymous vào một actor/key dùng chung.
- QuotationReplyRules chỉ nhận dữ liệu đã xác thực dưới transaction; nó không thay token
  verifier, SQL lock hoặc durable persistence. Replay cùng quyết định trả cũ; khác quyết
  định conflict, không sửa comment cũ và không phụ thuộc cache 30 ngày.

## Trang phản hồi đã làm và giới hạn

GET /quotation-response?token=... chỉ gọi ReadAsync; POST kiểm antiforgery, validate quyết
định/lý do rồi gọi ReplyAsync. Dữ liệu được HTML encode; có no-store/no-referrer/CSP;
lỗi validation giữ comment và form. Không lấy email từ body, không yêu cầu account.

IQuotationPublicReplyService là interface riêng báo giá, không phải contract Khiêm.
Chưa có adapter lưu thật hoặc DI đăng ký production: route trả HTTP503 rõ ràng khi thiếu
adapter. Test inject stub chỉ trong TestServer. Không coi trang/guard đã có là luồng ghi
phản hồi nguyên tử đã hoàn tất. Chưa có token thật từ publisher để thử end-to-end.

Các file mới: Application/Quotations/IQuotationPublicReplyService.cs, QuotationReplyRules.cs;
Api/Controllers/QuotationPublicReplyController.cs; unit QuotationReplyRulesTests.cs;
integration QuotationPublicPageTests.cs. QuotationReplyRequest chỉ cập nhật comment mô tả.
Giao diện WPF không đổi trong lượt này.

## Kết quả tự động lượt này — 22/10/2026

- Unit Quotation + CustomerContractTests + SchemaMappingTests: 113 đạt, 0 lỗi/skip.
- HTTP QuotationPublicPageTests + QuotationReadApiTests + QuotationTestDatabaseGuardTests
  + VerificationPageTests + CustomerEligibilityRecheckTests: 56 đạt, 0 lỗi/skip.
- HTTP tests build API thành công; WPF build riêng thành công, 0 warning/error.
- Lượt HTTP đầu: 2 assertion thất bại vì antiforgery thêm no-cache và HtmlEncode mã hóa
  Unicode. Đã sửa kiểm NoStore boolean/decode HTML; chạy lại đạt, không thay logic bảo vệ.
- Chưa chạy PostgreSQL, SMTP hoặc xem desktop trong lượt này; không tạo migration A/B/C.

### Lượt bổ sung setup/test sau đó cùng ngày

- Unit Quotation + CustomerContractTests + SchemaMappingTests: 116 đạt, 0 lỗi/skip.
- HTTP/stub/InMemory + guard + hồi quy LOG-20 được chọn: 57 đạt, 0 lỗi/skip.
- Các lượt này build API/project phụ thuộc thành công. Không chạy suite PostgreSQL.
- QuotationPostgreSqlPreflightTests vừa viết và biên dịch; chưa chạy, không kết nối DB.
- Tests PG workflow create/update/version/rollback/RowVersion/publish/reply đồng thời
  mới là danh sách cần viết trong runbook; chưa có implementation, không ghi là đã đạt.
- Template từ chối URL có credential/fragment; thêm test thứ tự dòng và không lộ liên hệ.
- Trang read-only của báo giá đóng không hiện form; test không tạo phản hồi.

### Lượt triển khai adapter phản hồi thật

- Thêm Infrastructure/Quotations/QuotationPublicReplyService.cs, QuotationReplyToken.cs;
  DI thêm IQuotationPublicReplyService -> QuotationPublicReplyService. Không đổi schema.
- Hash token 32-byte random/base64url có namespace LOG25.QuotationReply.v1 riêng;
  không thay generator/hash LOG-20, không rewrite token cũ hoặc fallback sang LOG-20.
  Publisher tương lai phải dùng cùng helper để link/hash khớp.
- ReadAsync chỉ đọc, kiểm scope/log/quotation/recipient, không consume token. Nháp phiên
  bản mới không chặn bản cũ; bản mới đã phát hành chặn quyết định mới của bản cũ.
- ReplyAsync xác thực token server, validate body, transaction READ COMMITTED, lock
  Request -> quotation -> token; kiểm lại sau lock, giữ response/status/token cùng commit.
  Replay từ quotation_responses, không từ account hoặc idempotency cache. Request đã xóa
  chặn phản hồi mới. Clock DB có thể vượt expiry sau check; P1273 trả không khả dụng và rollback.
- Đã chạy: Unit Quotation/CustomerContractTests/SchemaMappingTests 122 đạt, 0 lỗi/skip;
  HTTP/InMemory/guard/LOG-20 chọn lọc 61 đạt, 0 lỗi/skip; build API/phụ thuộc thành công.
- Lượt test adapter đầu lỗi JsonDocument do fixture InMemory mới chưa có converter;
  đã dùng lại GeoFactory sẵn có, không đổi model production; chạy lại đạt.
- InMemory kiểm adapter đọc thật + route anonymous/DI và input không hợp lệ trước
  transaction; KHÔNG chạy đường ghi PostgreSQL hợp lệ. Không kết luận SQL locks,
  rollback hoặc cạnh tranh đã đạt. PostgreSQL/SMTP/desktop chưa chạy lượt này.
- A/B/C vẫn chưa duyệt schema; chưa tạo migration hoặc thay cấu hình. Send/resend durable
  và idempotency command Admin vẫn chưa tích hợp. Không tự tạo contract Khiêm.
