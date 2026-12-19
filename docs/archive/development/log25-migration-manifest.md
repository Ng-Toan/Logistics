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

Phần bàn giao gốc bên trên ghi bằng chứng tại thời điểm áp SQL thủ công. Bản tích hợp
hiện đã có DbUp/MigrationCommands và các bộ PostgreSQL kiểm bootstrap, transaction,
constraint/race/rollback và upgrade fixture. Phải đọc kết quả test của lần review/CI
đang xét; không suy từ kết quả lịch sử hoặc từ build/mock/SMTP/test tay.

Không sửa file SQL đã áp để thay các comment lịch sử bên trong. Runner hiện xác minh
checksum của đúng tên LOG-25 đã phát hành; không đổi tên cho khớp quy ước mới.

## Hướng dẫn triển khai cho team

1. Xác minh đích DB và lịch sử/schema; không coi DB local của người thực hiện là DB team.
2. Backup custom, kiểm backup và dừng writer/API/worker liên quan trước DDL.
3. Đặt connection string/`Migrations:ExpectedDatabase` qua cấu hình ngoài repo, xác minh
   đích rồi dùng entry point hiện có để đọc lịch sử:
   `dotnet run --project src/Backend/Logistics.Api -- --database-command status`.
   Entry point này không khởi động host, seeder hoặc worker email.
4. DB mới **trống**: dùng `--database-command bootstrap`; runner quản lý toàn manifest
   và journal. DB đã managed: dùng `--database-command migrate` cho phần pending.
   Không áp baseline/file SQL thủ công rồi coi journal đã được tạo tương ứng.
5. DB legacy chưa có journal: chỉ dùng `verify-legacy`/`adopt-legacy` theo hướng dẫn DbUp,
   sau khi kiểm tra backup và token xác minh. Nếu đã có đối tượng LOG-25 áp thủ công mà
   thiếu journal, runner sẽ dừng; không chèn history, sửa checksum hoặc giả adopt để vượt
   guard. Cần đối soát/chốt phương án chuyển tiếp riêng. Không chạy lại SQL hoặc đổi tiền,
   current, snapshot hay bằng chứng để làm preflight đạt.
6. Kiểm schema/constraint/trigger và lịch sử sau commit; không tự restore đè DB khi chưa được phép.

Trước triển khai DB chung cần kiểm chứng DB mới và upgrade trên môi trường test riêng được cho phép.
SMTP, HTTPS URL, storage và keyring là cấu hình triển khai riêng, không copy secret/dữ liệu cá nhân
vào Git. Khiêm chưa tích hợp nên áp schema không đồng nghĩa luồng thanh toán đã sẵn sàng.
Thiết lập Windows local thường ngày theo [local-development.md](local-development.md).
Script `log25-acceptance.ps1` là môi trường test/capture riêng, không thay hướng dẫn
DbUp/setup cho DB đang được sử dụng và không phải lệnh chạy API hằng ngày.
