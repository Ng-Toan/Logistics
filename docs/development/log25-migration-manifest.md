# LOG-25 — manifest hiện hành (01/11/2026)

## Trạng thái và căn cứ

Ngày 29/10/2026, người sở hữu xác nhận các migration trung gian chưa phát hành/áp DB chung,
cho phép gom thành file tổng hợp. Đây là căn cứ lịch sử cho việc gom, không còn là trạng thái
"chưa áp dụng" của file tổng hợp.

Ngày 30/10/2026, người sở hữu tự chạy PowerShell và cung cấp log xác minh đích local riêng:
localhost:5433 / LogisticsDB / container logistics-postgres / user logistics / PostgreSQL 18.6.
Đã backup custom vào Downloads, kiểm exit code, kích thước và danh mục pg_restore --list;
chưa thử restore đầy đủ. Sau preflight, hai migration nền weekly schedule và request review
COMMIT thành công; file LOG-25 tổng hợp chạy --single-transaction, ON_ERROR_STOP, exit code 0.
Kiểm metadata sau đó xác nhận 10 bảng mới, 3 cột và các constraint đã validated, 21 trigger bật.
Đây là bằng chứng người sở hữu cung cấp; agent không kết nối lại DB ở lượt rà bàn giao.
Chưa có bằng chứng áp DB team hoặc lịch sử runner ghi nhận; không suy ra từ Git untracked.

File đã áp local phải giữ nguyên tên/nội dung; thay đổi tiếp theo bằng migration mới.
SHA256 ghi nhận ở lượt bàn giao 01/11/2026:
`0A9FA79A480E7648EA9CB02ABACAC5E84D3FE411922D64774791259D3AA21F07`.
Chưa có hash bản đã áp để độc lập so sánh byte-for-byte; không tự khẳng định hai hash đã đối chiếu.

## Một migration tiến LOG-25

`database/migrations/20261029_120001_LOG-25_manual_quotation_and_contracts.sql`

Chạy sau schema nền và các migration legacy sau, theo thứ tự:

1. `20261006_log17_gps_realtime_outbox.sql`
2. `20261006_log17_offer_realtime_outbox.sql`
3. `LOG-20_customer_code_sequence.sql`
4. `LOG-21_request_stop_location_confirmation.sql`
5. `20261017_log23_weekly_schedule.sql`
6. `20261018_request_review_soft_delete.sql`
7. Migration LOG-25 ở trên, đúng một lần trong transaction caller/runner.

Không chạy glob toàn thư mục. Không có BEGIN/COMMIT cấp transaction trong file mới;
BEGIN bên trong function/DO là cấu trúc PL/pgSQL, phải giữ nguyên.

## Nội dung thay thế

| Năm phần cũ chưa phát hành | Mục trong file tổng hợp |
|---|---|
| Optional PricingRule | 1. Báo giá / nullable FK |
| Whole VND | 2. Preflight tiền cũ, round từng dòng đến đồng, CHECK cuối |
| Outbox báo giá | 3. Outbox/attempt/index/trigger riêng |
| Nền hợp đồng/current | 4. Version, current, cọc/deadline, guard |
| Snapshot/tài liệu | 5. Snapshot, bộ file, signing/export metadata, freeze |
| Bổ sung toàn bộ LOG-25 | 6. Outbox hợp đồng, attempts và guard ACTIVE + job nguyên tử |

Các file cũ đã loại khỏi thư mục/manifest tiến; không áp cả cũ lẫn file tổng hợp.
Không sửa baseline/legacy, không tự đổi tiền cũ, không chọn current hoặc tạo bằng chứng giả.
Không có seed/fixture/rollback trong migration tiến. Rollback nullable cũ đã xóa theo yêu cầu.

## Nếu có môi trường test riêng đã dùng bộ cũ

Không chạy file tổng hợp chồng lên schema cũ và không tự drop dữ liệu test tay.
Người vận hành cần xác minh chủ sở hữu và xuất backup riêng trước; giữ DB test tay cũ,
chọn DB mới rỗng để chạy baseline + manifest mới. Chỉ tái tạo DB test tự động có thể bỏ
khi người sở hữu cho phép rõ. Nếu phát hiện bộ cũ đã dùng ở DB chung, dừng gom và giữ
nguyên file đã phát hành, thiết kế migration sửa tiến thay vì sửa lịch sử.

## Kiểm chứng

Đã áp local theo bằng chứng nêu trên; chưa chạy bộ PostgreSQL tự động cho transaction,
constraint/race/rollback hoặc nâng cấp fixture. Không coi build/mock, SMTP báo giá hay test tay
là bằng chứng các bài PostgreSQL đó đạt. Không có initializer/auto-migrate/auto-provision mới.

## Hướng dẫn triển khai cho team

1. Xác minh đích DB và lịch sử/schema; không coi DB local của người thực hiện là DB team.
2. Backup custom, kiểm backup và dừng writer/API/worker liên quan trước DDL.
3. Kiểm các phụ thuộc đúng thứ tự ở trên; không chạy lại schema nền hoặc file đã áp.
4. Chạy preflight dữ liệu; thiếu nền, áp dở hoặc không đạt thì dừng, không sửa tiền/current/snapshot giả.
5. Nếu chưa áp LOG-25, chỉ chạy file tổng hợp một lần bằng runner/caller quản transaction,
   dừng khi lỗi; không chạy song song các file trung gian cũ. Không chèn migration trước mốc
   lịch sử đã phát hành: runner phải dừng để người vận hành xử lý.
6. Kiểm schema/constraint/trigger và lịch sử sau commit; không tự restore đè DB khi chưa được phép.

Trước triển khai DB chung cần kiểm chứng DB mới và upgrade trên môi trường test riêng được cho phép.
SMTP, HTTPS URL, storage và keyring là cấu hình triển khai riêng, không copy secret/dữ liệu cá nhân
vào Git. Khiêm chưa tích hợp nên áp schema không đồng nghĩa luồng thanh toán đã sẵn sàng.