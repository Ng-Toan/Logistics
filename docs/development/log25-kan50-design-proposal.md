> Cập nhật 29/10/2026: LOG-25 đã gom thành **một migration** `20261029_120001_LOG-25_manual_quotation_and_contracts.sql`, chưa áp dụng. Các đề xuất/trạng thái cũ bên dưới là lịch sử, không phải bằng chứng nghiệm thu. Theo chỉ đạo mới nhất không provisioning hoặc chạy PostgreSQL. Xem [manifest hiện hành](log25-migration-manifest.md).

# KAN-50 — thiết kế đề xuất, chưa duyệt schema mở rộng

> Update 2026-10-23: C approved and implemented as review-only migrations.
> Latest C implementation, coordination and acceptance gates: [KAN-50 handoff](log25-kan50-implementation-handoff.md).
> Earlier pending-C statements below are historical; deposit integration remains unimplemented.


Tài liệu này không phải migration hoặc xác nhận đã hoàn thành KAN-50.
Nguồn: ba task người dùng cung cấp và SQL tham chiếu hiện có.
Không triển khai lập hợp đồng, PDF, ký/từ chối hoặc email hợp đồng sau ACTIVE.

## Phân biệt phiên bản

| Khái niệm | Phạm vi | Thay đổi khi nào |
|---|---|---|
| RowVersion | Một row/aggregate | SQL trigger tăng khi cập nhật để chống ghi đè |
| Quotation.VersionNumber | Các báo giá cùng Request | Server cấp cho bản báo giá mới; lưu sửa DRAFT không tăng |
| Contract.VersionNumber | Các hợp đồng cùng Request | Theo luồng phiên bản hợp đồng, độc lập hai trường trên |

Giữ ID phiên bản làm khóa ngoại cho payment/audit/token/file; không tham chiếu bằng mã hiển thị/thứ tự.

## Hiện trạng và phương án nền hợp đồng

Hiện có contracts, quotation_responses, email_action_tokens, email_delivery_logs,
audit và idempotency_requests; không dựng hệ thống song song. contracts có
UNIQUE(quotation_id), EF WithOne và UNIQUE(request_id,version_number).

### Các thay đổi schema đề nghị duyệt

| Nhóm migration dự kiến | Thay đổi cụ thể | Phụ thuộc/ảnh hưởng |
|---|---|---|
| Báo giá thủ công nullable | quotations.pricing_rule_id nullable, FK giữ nguyên | Đã được user duyệt riêng; file cũ chưa xác minh phát hành, không đổi tên/nội dung |
| Hợp đồng nhiều phiên bản | Bỏ unique contracts.quotation_id, EF WithMany, giữ unique mã và (request_id,version_number) | Chỉ nếu cho nhiều hợp đồng từ cùng quotation; payment/token tiếp tục dùng contract_id cũ |
| Hợp đồng hiện hành | Đề xuất cờ is_current và partial UNIQUE(request_id) WHERE is_current; cần chốt trạng thái được current và thời điểm chuyển | Trước tạo index phải audit dữ liệu trùng; không tự chọn bản thắng hay backfill current giả |
| Nội dung/snapshot | Thêm snapshot bất biến theo contract_id/version cho các bên, điểm/lô, giá/điều khoản | Chốt legal fields, schema version của JSON, nullable cho dữ liệu cũ; không truy vấn Customer live để tái hiện bản cũ |
| Bộ tài liệu/bằng chứng | Nhóm tài liệu FK contract_id, purpose EXPORTED_FOR_SIGNATURE/SIGNED_EVIDENCE; các file con FK group_id | Contract version đã xác định trước; composite FK hoặc trigger chống file gắn sang hợp đồng khác |
| Metadata ký/xuất PDF/từ chối | Người/thời điểm recorded signing, exported PDF, rejection reason và người ghi nhận nếu cần | Không thay nghĩa accepted_at hoặc sent_at; dữ liệu cũ để thiếu, không tạo bằng chứng giả |
| Audit/idempotency | Tận dụng các bảng hiện hữu, chỉ mở rộng nếu thiết kế chung cần và được duyệt | Key/hash/TTL/lease/replay/response redaction chưa chốt; không dựng bảng/cơ chế trùng |

Các nhóm trên là danh sách đề xuất, chưa tạo file SQL. Tên chính thức phải có timestamp
duy nhất theo database/AGENTS.md và mã LOG/KAN được team xác nhận trước khi tạo.
Schema gốc/legacy không sửa. Runner lo transaction; migration mới không chứa BEGIN/COMMIT.

## Snapshot và DTO dự kiến (chưa phát hành contract)

- ContractVersionSummary: contractId, requestId, quotationId, contractNumber,
  versionNumber, rowVersion, status, current flag.
- ContractSnapshot: schemaVersion; thông tin pháp lý hai bên; địa chỉ/liên hệ;
  điểm/lô và liên kết bằng ID; khoản phí/tổng/tiền tệ; điều khoản/cọc/thời hạn.
  Các trường pháp lý bắt buộc phải được leader chốt, không tự bịa dữ liệu.
- DocumentSet: setId, contractId, contractVersion, purpose, frozenAt, frozenBy.
- DocumentFile: fileId, setId, storageKey, originalName, contentType, byteLength,
  checksumAlgorithm/checksum, uploadedAt/by. Trả download URL được phân quyền,
  không lộ storage credential hoặc đường dẫn file hệ thống.
- SigningRecord: contractId/version, evidenceSetId, recordedBy/at,
  completedSigningAt. accepted_at chỉ được gán theo thời điểm hoàn tất ký.
- PdfExportRecord: contractId/version, documentFileId, exportedAt/by.
  Không dùng sent_at thay exportedAt: sent_at chỉ gửi email.

Không thêm DTO public cho các tên này đến khi contract chung được duyệt, tránh hai team
triển khai theo chữ ký khác nhau. Chưa chọn package PDF/storage/antivirus hoặc giới hạn file.

## Bảo vệ dữ liệu và tài liệu

- Bộ bằng chứng nhiều file, không một path duy nhất hoặc ghi đè file của bản trước.
- Khi cố định: cấm sửa/xóa/relink metadata và nội dung; thay đổi phải có bộ/bản mới.
- Dữ liệu cũ không tự đánh dấu đã ký/đã có bằng chứng. Trường chưa biết để NULL.
- Audit theo contract_id và version; lưu actor/action/time/correlation, không ghi token,
  secret hoặc toàn bộ nội dung nhạy cảm vào log mặc định.
- Database transaction không bao trùm upload object storage. Cần chốt staging/finalize,
  dọn orphan, kiểm hash và cách thất bại giữa upload và commit trước khi triển khai.
- Chỉ một current contract theo Request được bảo vệ bằng DB, không chỉ kiểm Count ở service.
  Chuyển current cũ/mới và audit trong cùng transaction; không sửa ACTIVE phục vụ sửa báo giá.

## Idempotency và email

Đề xuất dùng IdempotencyRequest hiện có: phạm vi actor + method + path + key;
hash payload chuẩn hóa; key trùng/payload khác báo conflict; completed trả response đã lưu;
processing/lease hết hạn cần policy được duyệt, không thực thi hai lần.
Chưa chốt TTL, response lưu gì, xử lý crash trước/sau commit hoặc replay kết quả hết hạn.
Không tự triển khai command gửi dựa trên giả định. Token public không dùng accountId,
cần thiết kế phạm vi và xử lý replay tương thích bảng hiện có.

EmailDeliveryLog hiện có theo dõi gửi; cần phân biệt failed với provider outcome unknown.
Không tạo lại quotation chỉ vì SMTP lỗi. Chưa đổi schema/log enum cho unknown đến khi duyệt.
GET chỉ đọc; POST quyết định. quotation_responses unique quotation_id làm guard một phản hồi cuối.
Email nhận phản hồi lấy từ token server, không tin body. Replay cùng quyết định khác với đổi ý;
replay sau hạn token vẫn cần chốt. Các hành vi này chưa có endpoint thực thi.

## Điểm nối Khiêm

Hai khả năng bắt buộc: lấy/tạo link cọc theo contract và đọc trạng thái cọc theo contract.
Giữ contractId/version ở điểm gọi; không dùng quotationId thay contractId.
Cần Khiêm/leader cung cấp interface/DTO đã duyệt: amount/currency, payment status enum,
expiry, error code, authorization và idempotency scope. Không tự đổi chữ ký dùng chung.

## Thứ tự và test nghiệm thu đề xuất

1. Audit schema/dữ liệu cũ read-only trên môi trường được phép; chốt current và legal snapshot.
2. Migration nullable báo giá theo trạng thái phát hành thực tế; triển khai null-safe DTO/query.
3. Migration quan hệ contract/version rồi snapshot/documents/metadata và guard bất biến.
4. Cập nhật EF/fixture theo manifest; không chạy migration tự động trong ứng dụng.
5. PostgreSQL test riêng: DB sạch và DB nâng cấp có dữ liệu; hai writer tạo current,
   hai version từ cùng quotation, sai FK version, sửa/xóa bộ frozen, rollback giữa các bước,
   RowVersion cũ; kiểm payment/audit/token cũ vẫn trỏ đúng row.
6. Kiểm idempotency crash/replay và storage finalize khi contract chung được chốt.

Chưa chạy PostgreSQL; không coi test model/InMemory là nghiệm thu các guard ở trên.
