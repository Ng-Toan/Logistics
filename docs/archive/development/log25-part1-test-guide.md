# LOG-25 — checklist test tay sau khi môi trường được phép đã sẵn sàng

Hiện chỉ chạy build/unit/HTTP InMemory/WPF mock. Không chạy setup, Docker, SQL hoặc DB thật.
Không mở API mặc định để test vì có thể trỏ LogisticsDB của ứng dụng.
Chuẩn bị database được phép, migration theo [manifest](log25-migration-manifest.md), cấu hình
process/copy riêng ngoài repo, Admin, Customer hoạt động/đã xác minh và Request NORMAL/APPROVED.
Đọc cấu hình đích và DB identity trước mọi migration/fixture/test ghi.

## Nháp báo giá trước

1. Không chọn PricingRule; nhập dòng Cước vận chuyển: 2.5 × 100000 = 250000;
   Phí bổ sung: 0.125 × 100 = 13; Phí thử: 0.5 × 1 = 1. Lưu, đóng, mở lại: tổng 250014,
   đủ ba dòng, mã QUO-server và version đúng Request. Không cộng VAT.
2. Sửa số lượng dòng đầu thành 3, lưu/mở lại: tổng 300014; version báo giá giữ nguyên.
3. Thử số lượng 0/-1/0.0001; đơn giá 100.01/-1; dấu phẩy 1,25; mô tả trắng/251 ký tự.
   Phải báo đúng dòng, không đổi text đã nhập hoặc lưu sai tổng.
4. Hai cửa sổ sửa cùng nháp: phiên lưu trước thành công, phiên sau conflict và giữ dữ liệu.
5. Hủy không lưu; lỗi API/timeout không tự tạo lại bản mới hoặc mất form.
6. Customer ngừng hoạt động/chưa xác minh sau khi mở form: server phải từ chối lưu/gửi.

## Phát hành và phản hồi

Dùng local email capture hoặc fake transport được tách riêng; không dùng người nhận thật.
Phát hành: SENT + token + outbox; trạng thái email theo dõi riêng. GET link không đổi dữ liệu,
POST mới ghi quyết định. Thử ACCEPTED, REJECTED/REVISION_REQUESTED có lý do, token sai/hết hạn,
POST trùng/cạnh tranh. Resend dùng cùng token/nội dung/hạn; Unknown phải xác nhận nguy cơ trùng.
Nháp revision chưa vô hiệu bản cũ; phát hành revision mới mới supersede.

## Hợp đồng/PDF

1. Chọn báo giá ACCEPTED; vào Hợp đồng → Tạo từ báo giá ACCEPTED. Nhập thông tin pháp lý
   đã được kiểm tra của hai bên; không dùng dữ liệu minh họa làm hợp đồng thật.
2. Tổng 100005: server trả cọc 30002, còn lại 70003. Không có ô sửa tổng/RequestId/QuotationId.
3. Nháp thiếu điều khoản/đại diện/MST/địa chỉ: được lưu nhưng xuất phải báo trường thiếu.
4. Xuất: PDF lưu thành công rồi PENDING_CONFIRMATION. Render/storage lỗi giữ DRAFT.
   Sửa nháp ở cửa sổ khác trong lúc render phải conflict; không gắn PDF cũ vào bản mới.
5. Tải/in lại; thay template/config/dữ liệu khách sau đó không đổi bytes PDF đã lưu.
6. Revision giữ giá tạo draft mới + supersede cũ nguyên tử. Đổi giá dùng nút báo giá chỉnh sửa;
   save revision ngừng hợp đồng cũ nguyên tử; bản cũ không ký tiếp được.

## Bằng chứng/ký/từ chối

1. Upload PDF/JPG/PNG hợp lệ, nhiều trang/file; kiểm thứ tự lên/xuống/xóa trước ký.
2. File rỗng/hỏng/giả đuôi, >5.000.000 byte, tổng >10.000.000 byte hoặc file thứ 11 phải bị chặn.
3. Upload không tự ACTIVE. Không chọn thời gian hoặc chưa xác nhận đủ trang/chữ ký thì không ký.
4. Thời điểm ký tương lai, stale RowVersion, sai current/version phải bị từ chối.
5. Ghi nhận: ACTIVE + signing metadata + freeze + audit Admin + job nguyên tử.
   Bấm lặp/hai cửa sổ không tạo hai signing record/job. ACTIVE không sửa/xóa/relink bằng chứng.
6. Từ chối ký phải có lý do và audit; giữ file/history, không cấp quyền thanh toán bản REJECTED.
7. API/download không đăng nhập hoặc role Driver bị chặn; file của hợp đồng khác trả 404.

## Email hợp đồng và cọc

Chưa có adapter Khiêm thật thì production phải báo unavailable; không coi stub là tích hợp.
Khi có adapter: ACTIVE → lấy đúng link trang hệ thống → QR → email toàn bộ bản ký nguyên hash.
Lỗi link/email giữ ACTIVE. Recipient hiện tại khác snapshot/chưa xác minh phải báo lỗi,
không đổi người nhận. Retry 1/5/15 phút; hết lượt Failed; Unknown không auto retry.
Gửi lại EMAIL cùng link/nội dung/bản ký, không cấp lại link hoặc kéo dài hạn.
Lần SMTP success đầu đã được ghi mới có sent_at/deposit_due_at +48h; restart/recovery và
SMTP-success/DB-ack-failure cần test thật. Không tự nhận cọc, không đổi Request/Trip.

## Điều kiện chưa được chứng minh

PostgreSQL mới/nâng cấp (payment/token/audit), transaction/rollback/race/idempotency thực,
restart worker/API, desktop/scaling và SMTP provider với MIME gần giới hạn chưa kiểm.
InMemory, fake và unit provider recreation không thay thế các kiểm tra này.
