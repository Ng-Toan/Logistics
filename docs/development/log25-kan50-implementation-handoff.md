# LOG-25 — nền hợp đồng và luồng triển khai

## Source hiện có

ContractOperations DTO, ContractSnapshotData và ContractInputValidation nằm trong Contracts/Application.
ContractService thực thi nháp/revision/export/evidence/sign/reject/resend qua command runner.
CurrentContractReader trả NeedsReview khi lịch sử không xác định; không tự chọn current.
ContractPriceRevisionGuard vẫn xử lý ngừng hợp đồng chờ ký + nháp báo giá trong cùng transaction.

Snapshot schema 3 chứa dữ liệu nghiệp vụ và Terms riêng. Tên khách/Request/Quotation/tổng tiền
lấy từ server; Admin chỉ sửa đại diện, địa chỉ cần bổ sung, thông tin bên cung cấp, điều khoản,
phiên bản điều khoản và ghi chú. Không có điều khoản pháp lý tự sinh.
Thiếu dữ liệu bắt buộc thì chặn xuất; PDF đã cố định được tải lại đúng bytes.

## Tài liệu và ký

Storage ngoài webroot, khóa file server cấp, SHA-256 và endpoint Admin kiểm đúng contract/file.
PDFsharp-MigraDoc render tiếng Việt; SkiaSharp giải mã ảnh và PdfReader mở nội dung PDF.
Giới hạn 10 file, 5.000.000 byte/file, tổng 10.000.000 byte; giới hạn tài nguyên decoder
100 trang PDF/file và 16 triệu pixel/ảnh. Bản ký không nén/xoay/watermark.

IO/render ngoài transaction; final command khóa Request → Quote → Contract và kiểm lại
RowVersion/current. File chưa được DB tham chiếu được giữ riêng tư; endpoint inventory
chỉ liệt kê ứng viên cũ hơn 24 giờ để operator dừng writers, backup và đối soát trước khi xử lý.
Không có tác vụ startup xóa file theo timeout hoặc tự dọn sau outcome chưa rõ.

Ghi nhận ký dùng actor Admin từ phiên đăng nhập, UTC server, giờ nhập Việt Nam; không kiểm OCR.
WPF nhập phút, backend chấp nhận cùng phút xuất PDF nhưng không tự bịa giây.
Freeze set/signing record/ACTIVE/audit/job phải commit cùng transaction. Phần này chưa chạy PG.

## Email, cọc và ranh giới

Email job/attempt riêng, không đổi IEmailSender hay token xác minh LOG-20.
Payload chứa subject/HTML template/recipient/file manifest cố định và được Data Protection mã hóa.
Link lần đầu được mã hóa và giữ bất biến; resend chỉ gửi EMAIL, không cấp/rotate/gia hạn link.
Worker lưu transport journal trước ack business; journal success đã ghi có thể recovery deadline.
Nếu không biết SMTP có nhận hay không, Unknown giữ nguyên, không bịa sent_at/deposit_due_at.

ContractEmailOptions.PaymentPublicOrigin phải là origin HTTPS trang thanh toán hệ thống,
không URL VNPay. Adapter Khiêm chỉ là interface đề xuất trong IContractService.cs:
GetOrCreateAsync(contractId), ReadAsync(contractId). Default production báo unavailable.
Không khởi tạo giao dịch, callback, đánh dấu nhận cọc, đổi Request hay tạo Trip.

## Migration

Đúng một file tổng hợp theo [manifest](log25-migration-manifest.md); chưa áp dụng.
Chưa chạy PostgreSQL và không có initializer/migration runner mới khi mở app.
