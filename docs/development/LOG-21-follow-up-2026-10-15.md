# LOG-21 — Sửa lỗi sau khảo sát, 15/10/2026

Branch feature/LOG-21-ManualTransportRequest. Giữ thay đổi cũ; không sửa schema/migration,
Docker, User Secrets, connection string, package hoặc tài liệu nguồn. Không chạy SQL/ghi DB
đang dùng; không commit/push/merge. File migration/entity/mapping từ phiên trước vẫn được giữ.

## Các mục được phép sửa

| Mục | Thay đổi | Bằng chứng |
|---|---|---|
|1.2|Cargo có ClientKey; response ghi trả ClientKey của điểm/lô. Server ghép key với ID entity thật; WPF ghép theo key, không sequence/queue.|ResponseCorrelationTests; ReversedResponse_CorrelatesRowsByKeysAndSyncsConfirmation; MissingCorrelation_FailsSafelyWithoutAssigningWrongIds|
|1.3|Phân biệt trang yêu cầu/trang đã tải; chỉ commit metadata sau response hợp lệ. Giữ dữ liệu và metadata khi lỗi/hủy; từ chối response của tiêu chí cũ.|PagingFailure_KeepsCommittedMetadataAndRows; ChangedFilterWhilePageIsPending_DoesNotApplyStaleResult|
|1.4|Submit errors dùng StopsById[id]/CargoLotsById[id]; DTO errors giữ index payload. WPF ánh xạ về đúng dòng/tab, hỗ trợ JSON path và prefix request.|SubmissionValidationTests; SubmitError_ByPersistedId_SelectsCorrectLotDespiteResponseOrder; JsonOrDtoFieldError_SelectsCorrectStopAndTab|
|1.6|Sau lưu cập nhật LocationConfirmedAt từ response, bỏ token tạm của lần lưu. Chuỗi tọa độ tương đương/địa chỉ chỉ thêm whitespace không làm mất xác nhận; đổi giá trị thực thì mất.|ReversedResponse...; EquivalentCoordinateFormatting_DoesNotInvalidateConfirmation|
|1.7|LastPersistedResult tách SavedResult của thao tác hoàn chỉnh. Cập nhật heading ngay khi lưu; submit lỗi nói rõ đã lưu nháp. Caller refresh khi có dữ liệu đã lưu, kể cả DialogResult không true.|EditorSaveTests; RequestView.CreateDraft_Click/EditDraft_Click; desktop refresh thực chưa thử|
|1.8|Hàm tích hợp form–Map độc lập, không dựng Map mới; giữ typed API/provider errors, cảnh báo ngoài vùng theo server.|RequestLocationSelectionFlowTests; Window handler catch401/403/503/GeoApiException và warning|

ClientKey là correlation key phiên form/payload, không phải mã hiển thị/thứ tự. Id database vẫn
là định danh lưu lâu dài. GET không biết key phiên form; POST/PUT echo key từng dòng. CargoLotInput
tự cấp key khi client cũ bỏ qua field để giữ tương thích; WPF luôn gửi key ổn định của dòng.
Key lô không được rỗng/trùng. Map CargoLinks được bổ sung ClientKey lô (optional trong contract),
không yêu cầu lưu Guid vào database.

## Xác minh nghi ngờ

- 2.1: test query thực bằng InMemory cho thấy Search="fixture" có kết quả và "FIXTURE" không có
  với dataset test. Chưa kiểm collation PostgreSQL; không thay Contains, không tự đặt quy tắc
  hoa/thường/không dấu. Chưa kết luận đây là lỗi nghiệp vụ.
- 2.2: VeryLongFraction_IsNotSilentlyRounded đã fail trước sửa: parser cũ không báo precision cho
  1.0000000000000000000000000000000000001. Sửa bằng kiểm lexical trước chuyển decimal, dùng
  giới hạn SQL hiện có3/6/2. JSON converters bảo vệ cả HTTP; giữ null, số0, trailing zeros và
  exponent hợp lệ, WPF vẫn dùng định dạng dấu chấm/không exponent như trước.
- 2.3: mock thay điểm khác trong lúc chờ API tái hiện snapshot đổi. Kiểm lại cả context sau await,
  từ chối áp dụng, không chỉ kiểm điểm đích.
- 2.4: mock picker bỏ qua cancellation làm task không tự kết thúc. Truyền cancellation theo vòng
  đời cửa sổ và WaitAsync(token); test cancellation/late result không áp dụng dữ liệu. Toàn vẫn
  phải đóng UI và dọn provider request khi nhận cancellation; chưa kiểm WebView2/modal thực.

## Kết quả

- Full UnitTests:332 pass,0fail,0skip.
- Full WPF tests:70 pass,0fail,0skip.
- Integration filter chỉ PaginationTests/CustomerEligibilityRecheckTests/AccessPolicyRegressionTests/
  VerificationPageTests:88 pass,0fail,0skip. GeoFactory dùng InMemory và providers/email giả.
- Backend/WPF build thành công. Git diff --check đạt. Cảnh báo NU1902/NU1903 package có sẵn vẫn tồn tại;
  không đổi package trong phiên này.

0skip của filter trên **không phải** PostgreSQL đạt: các test PostgreSQL không được chọn chạy.
Hai biến DB test đã kiểm tra đều trống. Đã thêm2ca PostgreSQL (reorder giữ ID/link; đổi địa chỉ
xóa xác nhận sau mở lại) nhưng chưa chạy. Guard Customer đã test trạng thái mới nhất bằng
InMemory, chưa chứng minh locking/transaction của update/submit trên PostgreSQL.

```powershell
dotnet test tests/Logistics.UnitTests --no-restore
dotnet test tests/Logistics.Admin.Wpf.Tests --no-restore
dotnet test tests/Logistics.IntegrationTests --no-restore --filter "FullyQualifiedName~PaginationTests|FullyQualifiedName~CustomerEligibilityRecheckTests|FullyQualifiedName~AccessPolicyRegressionTests|FullyQualifiedName~VerificationPageTests"
```

## Chờ quyết định, chưa triển khai chính sách

### 1.1 receipt
Phương án tối thiểu: điểm đã lưu ràng buộc RequestId/StopId/RowVersion, dùng phiên bản hiện có;
điểm mới cần phân biệt receipt của phiên tạo với receipt cập nhật điểm đã lưu. WPF đã sync receipt
tạm sau lưu nhưng backend chưa đổi policy replay. Cần cập nhật DTO confirm và kiểm version nếu
chọn phương án này; có thể không cần schema. Token dùng một lần/expiry/nonce cần leader chốt,
không tự thêm bảng hoặc thời hạn. Test replay chưa được biến thành assertion chấp nhận lỗi.

### 1.5 chưa kiểm vùng
Thêm trạng thái NotEvaluated vào enum/CHECK/default hoặc trường kiểm vùng riêng đều cần xem xét
migration và module đọc dữ liệu. Không quyết định backfill cho leader. Phiên này không thay giá trị
InArea hiện tại cho nháp rỗng; vấn đề khảo sát vẫn còn, DTO hiển thị NotEvaluated chỉ là cách trình bày.

### 3.2 ý nghĩa xác nhận Map
Hiện receipt là acknowledgement Admin, không chứng minh sự kiện UI Map. Leader cần xác nhận
cách hiểu này hoặc chốt dữ liệu nguồn/audit cần thêm. Có thể tận dụng audit hiện có; không tự tạo
state machine, provider proof hoặc schema. Toàn phụ trách Map/preview/cancel; Tess phụ trách form/API.

## Còn bị chặn

Map adapter thật chưa có; PostgreSQL tests và desktop lưu→mở→sửa→gửi chưa xác minh. Tài liệu
leader cũ ở Downloads chưa tìm lại được. LOG21 chưa đủ điều kiện nghiệm thu; báo cáo14/10 là
lịch sử lần chạy trước, không phải kết quả hiện tại sau sửa.
