# LOG-21 — Báo cáo triển khai và kiểm thử, 14/10/2026

Branch: feature/LOG-21-ManualTransportRequest. Giữ các thay đổi đầu phiên, tận dụng code đã có.
Không commit/push/merge. Không đổi Docker/User Secrets/connection string; không chạy SQL vào DB
local/team. Migration riêng đã được chuẩn bị theo trả lời “cứ setup đầy đủ”, chưa áp dụng.

## Acceptance Criteria và bằng chứng

| Tiêu chí | Trạng thái | File/bằng chứng và giới hạn |
|---|---|---|
| DTO chung tạo/cập nhật/danh sách/chi tiết, identity và graph | Đạt ở mức unit | Contracts/TransportRequests; DraftValidationTests, InputBoundaryTests |
| API danh sách phân trang/lọc | Đạt ở mức test query/API policy | TransportRequestReadService.GetPageAsync; PaginationTests (InMemory cho query, không chứng minh SQL) |
| AdminOnly mọi endpoint | Đạt | AccessPolicyRegressionTests, gồm list/detail/create/update/confirm/submit; JWT middleware thật |
| Customer eligible mỗi lần lưu/gửi | Chưa kiểm thử PostgreSQL bản mới | WriteService/Create/Update/Submit gọi CustomerService và khóa Customer; PG unverified test skip |
| Tạo nháp nhiều điểm/lô, lưu dữ liệu thật | Chưa kiểm thử bản mới | Code đã có; người dùng đã thử bản trước; PG workflow hiện skip do thiếu môi trường mới |
| Chỉ sửa Draft, version cũ409 | Chưa kiểm thử PostgreSQL bản mới | Update/Submit checks và SQL lock; test hai writer skip |
| Tổng kg/m³ do backend tính cả lô | Chưa kiểm thử PostgreSQL bản mới | CalculateTotals; workflow test asserted100/120 thay vì nhân10, nhưng skip |
| Validation rỗng/whitespace/max/numeric/time/link | Đạt cho tình huống có test | InputBoundaryTests/DraftValidationTests/WPF EditorValidationTests; không tuyên bố mọi nguồn nghiệp vụ đã đối chiếu |
| Transaction rollback root/children | Chưa kiểm thử | Hai test failure-before-commit PostgreSQL đã viết, skip; không dùng InMemory kết luận |
| Draft→PendingReview, chặn sửa/gửi tiếp | Chưa kiểm thử PostgreSQL | Submit service/API/WPF đã có; workflow test skip |
| WPF ba mục, giữ input/thoát busy/chống double-click | Đạt mức model/client; desktop chưa kiểm thử | 54 WPF tests pass, XAML build pass; không thao tác desktop thật |
| Chọn điểm/lô đúng identity, reorder | Đạt logic; SQL chưa kiểm thử | graph/SubmissionValidationTests, editor item tests; FK SQL workflow skip |
| Map hủy/late/wrong identity | Đạt helper/client contract, chưa desktop | RequestStopLocationSelectionTests; Window checks ContextVersion và current snapshot |
| Map thực/route preview | Bị chặn | IRequestStopLocationPicker chưa có implementation do Toàn bàn giao; không fake success |
| Giữ/xóa xác nhận sau lưu/mở/sửa | Chưa kiểm thử PostgreSQL | timestamp+signed receipt đã triển khai; migration chưa áp dụng; workflow skip |
| Vùng trong/ngoài/unavailable | Đạt receipt unit; luồng thật chưa kiểm thử | LocationReceiptTests; existing IServiceAreaValidator, unavailable503/OutsideWarning |
| Hồi quy LOG20 | Đạt unit/client/web subset; PG chưa kiểm thử | Full unit và WPF suites; Customers web tests pass,19 workflow PG skip |
| Build/test | Đạt các lệnh đã chạy | Bảng dưới; không phải toàn bộ solution/end-to-end |
| Nghiệm thu full create→Map→save→reopen→edit→submit | Bị chặn | cần adapter thật, áp dụng migration đúng môi trường và DB test riêng |

## Kết quả cuối cùng

| Lệnh/suite | Pass | Fail | Skip |
|---|---:|---:|---:|
| Logistics.UnitTests, toàn bộ |323|0|0|
| Logistics.Admin.Wpf.Tests, toàn bộ |54|0|0|
| Integration subset TransportRequests + AccessPolicyRegressionTests + Customers |86|0|27|
| Tổng các suite đã chạy |463|0|27|

27 skip =8 PostgreSQL LOG21 +19 PostgreSQL LOG20. Biến DB test đều chưa cấu hình.
Backend build riêng đạt0error/0warning; WPF build đạt và được build lại trong tests.
Git diff --check đạt. Có cảnh báo package NU1902/NU1903 có sẵn (Pkcs/SignalR); chưa nâng ngoài task.
Options trong UnitTests đã đổi10.0.12→10.0.13 vì dependency HealthChecks10.0.13 gây NU1605 trước đó.
Lỗi fixture phân trang InMemory với JsonDocument đã sửa bằng tái sử dụng GeoFactory của repo;
không xóa/bỏ assertion dữ liệu để che lỗi.

## Validation đã bổ sung / lỗi đã sửa

- Trim required strings trước DataAnnotations và lưu; test max/max+1/whitespace.
- Xác nhận signed receipt ràng buộc identity/address/coordinate; không nhận boolean/timestamp giả.
- Chặn submit thiếu pickup/delivery/lô hoặc xác nhận; kiểm ownership và loại điểm từ database.
- Parse số WPF không đổi dấu phẩy thành giá trị sai; overflow báo lỗi. Optional null khác0.
- Bắt timezone underflow thay vì để DateTimeOffset throw ngoài handler lưu; test0001-01-01.
- Lưu nháp trước submit cập nhật ID/version/mã lô trong form, để submit validation lỗi vẫn sửa
  được snapshot đã lưu. Form giữ fields, chọn tab liên quan và hiển thị messages có trường/mục.
- Chống bấm Save/Submit khi đang xử lý; test API pending chỉ có1request.
- Unknown outcome/mất kết nối/500 chặn retry, yêu cầu đối chiếu. Không có idempotency POST backend;
  user tự tạo lại từ cửa sổ khác vẫn có thể tạo yêu cầu khác. Không cam kết exactly-once.
- Sửa file code Editor/Detail đang đặt ngược tên từ trước; giữ nội dung chức năng.
- Xác nhận route/Map thật, PostgreSQL locks/rollback và desktop bindings chưa có evidence mới.
- Không tự thêm regex đơn vị, yêu cầu thể tích hay thứ tự header times chưa được nguồn xác lập.
  Các tài liệu leader ở Downloads cũ không còn tìm thấy; cần bản gốc để đối chiếu bổ sung.

## File và vai trò

- Contracts/TransportRequests: DTO chung cho form/API, paging, submit, acknowledgement.
- Application/TransportRequests: interfaces, validation nháp và điều kiện submit.
- Infrastructure/TransportRequests: query, transaction create/update/submit, chữ ký xác nhận.
- RequestStop entity/mapping + migration riêng: nullable timestamp; không backfill giả.
- TransportRequestsController + DependencyInjection: Admin routes và đăng ký services.
- WPF Services: API client, paging/submit/confirm, field-error transport và Map contract.
- WPF ViewModels/Views Requests: form, identity links, cảnh báo xóa, save/submit/busy, paging.
- Unit/Integration/WPF tests: validation, query/policy, opt-in PG, transport/UI model regression.
- SqlSchemaReference/UnitTests.csproj: kiểm source SQL cộng extension migration riêng, không sửa SQL chuẩn.
- App.xaml.cs và RequestView đã có thay đổi đầu phiên; được giữ và sử dụng, không thay lại shell.

Xem LOG-21-validation-matrix.md và LOG-21-manual-transport-requests.md để chạy/setup/checklist.
Ví dụ chung LOG-21-draft-example.json có2pickup/2delivery/3lots; chỉ là DTO minh họa, chưa xác nhận.

## Toàn cần bàn giao

Implementation IRequestStopLocationPicker dựa trên Map hiện có, đăng ký DI. Form đã truyền tất cả
Stops và CargoLinks với Guid identity, database ID nếu có, order/address/coordinate và ContextVersion.
Admin confirm trả đúng ClientKey/address/decimal coords≤6dp và echo ContextVersion; Cancel→null.
Toàn xử lý provider failure/unavailable/outside và route preview có sẵn, invalidate proposal/route
khi snapshot đổi; không tạo Trip/RoutePlan. Tess đã nối form/API receipt và save/submit. Không giao
API, transaction hay nghiệp vụ submit cho Toàn. Khi adapter sẵn sàng cần thử luồng thật chung.

## Kết luận

LOG-21 **chưa đủ điều kiện hoàn thành**. Code độc lập đã được triển khai và các suite trên đạt,
nhưng không đóng task trước khi adapter Map thật và PostgreSQL/full desktop flow được xác minh.

## Danh sách file trên branch để review

Danh sách dưới gồm cả phần LOG21 đã có trước phiên và phần bổ sung; không có nghĩa mọi file
đều được tạo mới trong lượt này.
- [database/migrations/LOG-21_request_stop_location_confirmation.sql](C:/Project/Logistics/database/migrations/LOG-21_request_stop_location_confirmation.sql)
- [docs/development/LOG-21-draft-example.json](C:/Project/Logistics/docs/development/LOG-21-draft-example.json)
- [docs/development/LOG-21-manual-transport-requests.md](C:/Project/Logistics/docs/development/LOG-21-manual-transport-requests.md)
- [docs/development/LOG-21-validation-matrix.md](C:/Project/Logistics/docs/development/LOG-21-validation-matrix.md)
- [src/Backend/Logistics.Api/Controllers/TransportRequestsController.cs](C:/Project/Logistics/src/Backend/Logistics.Api/Controllers/TransportRequestsController.cs)
- [src/Backend/Logistics.Application/TransportRequests/IRequestLocationConfirmationService.cs](C:/Project/Logistics/src/Backend/Logistics.Application/TransportRequests/IRequestLocationConfirmationService.cs)
- [src/Backend/Logistics.Application/TransportRequests/ITransportRequestReadService.cs](C:/Project/Logistics/src/Backend/Logistics.Application/TransportRequests/ITransportRequestReadService.cs)
- [src/Backend/Logistics.Application/TransportRequests/ITransportRequestWriteService.cs](C:/Project/Logistics/src/Backend/Logistics.Application/TransportRequests/ITransportRequestWriteService.cs)
- [src/Backend/Logistics.Application/TransportRequests/TransportRequestDraftValidator.cs](C:/Project/Logistics/src/Backend/Logistics.Application/TransportRequests/TransportRequestDraftValidator.cs)
- [src/Backend/Logistics.Application/TransportRequests/TransportRequestSubmissionValidator.cs](C:/Project/Logistics/src/Backend/Logistics.Application/TransportRequests/TransportRequestSubmissionValidator.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/CargoLotInput.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/CargoLotInput.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/ConfirmRequestLocationRequest.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/ConfirmRequestLocationRequest.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/CreateTransportRequestDraftRequest.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/CreateTransportRequestDraftRequest.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/RequestStopInput.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/RequestStopInput.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/SubmitTransportRequestRequest.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/SubmitTransportRequestRequest.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/TransportRequestDraftInput.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/TransportRequestDraftInput.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/TransportRequestListQuery.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/TransportRequestListQuery.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/TransportRequestResponses.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/TransportRequestResponses.cs)
- [src/Backend/Logistics.Contracts/TransportRequests/UpdateTransportRequestDraftRequest.cs](C:/Project/Logistics/src/Backend/Logistics.Contracts/TransportRequests/UpdateTransportRequestDraftRequest.cs)
- [src/Backend/Logistics.Domain/Entities/RequestStop.cs](C:/Project/Logistics/src/Backend/Logistics.Domain/Entities/RequestStop.cs)
- [src/Backend/Logistics.Infrastructure/DependencyInjection.cs](C:/Project/Logistics/src/Backend/Logistics.Infrastructure/DependencyInjection.cs)
- [src/Backend/Logistics.Infrastructure/Persistence/Configurations/RequestStopConfiguration.cs](C:/Project/Logistics/src/Backend/Logistics.Infrastructure/Persistence/Configurations/RequestStopConfiguration.cs)
- [src/Backend/Logistics.Infrastructure/TransportRequests/RequestLocationConfirmationService.cs](C:/Project/Logistics/src/Backend/Logistics.Infrastructure/TransportRequests/RequestLocationConfirmationService.cs)
- [src/Backend/Logistics.Infrastructure/TransportRequests/TransportRequestReadService.cs](C:/Project/Logistics/src/Backend/Logistics.Infrastructure/TransportRequests/TransportRequestReadService.cs)
- [src/Backend/Logistics.Infrastructure/TransportRequests/TransportRequestWriteService.cs](C:/Project/Logistics/src/Backend/Logistics.Infrastructure/TransportRequests/TransportRequestWriteService.cs)
- [src/Backend/Logistics.Infrastructure/TransportRequests/TransportRequestWriteService.Submit.cs](C:/Project/Logistics/src/Backend/Logistics.Infrastructure/TransportRequests/TransportRequestWriteService.Submit.cs)
- [src/Backend/Logistics.Infrastructure/TransportRequests/TransportRequestWriteService.Update.cs](C:/Project/Logistics/src/Backend/Logistics.Infrastructure/TransportRequests/TransportRequestWriteService.Update.cs)
- [src/Frontend/Logistics.Admin.Wpf/App.xaml.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/App.xaml.cs)
- [src/Frontend/Logistics.Admin.Wpf/Services/AuthenticationApiException.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Services/AuthenticationApiException.cs)
- [src/Frontend/Logistics.Admin.Wpf/Services/ITransportRequestApiClient.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Services/ITransportRequestApiClient.cs)
- [src/Frontend/Logistics.Admin.Wpf/Services/Maps/IRequestStopLocationPicker.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Services/Maps/IRequestStopLocationPicker.cs)
- [src/Frontend/Logistics.Admin.Wpf/Services/TransportRequestApiClient.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Services/TransportRequestApiClient.cs)
- [src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestCargoEditorItem.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestCargoEditorItem.cs)
- [src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestDetailViewModel.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestDetailViewModel.cs)
- [src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestEditorViewModel.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestEditorViewModel.cs)
- [src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestEditorViewModel.Rows.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestEditorViewModel.Rows.cs)
- [src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestEditorViewModel.Save.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestEditorViewModel.Save.cs)
- [src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestListViewModel.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestListViewModel.cs)
- [src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestStopEditorItem.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/ViewModels/TransportRequestStopEditorItem.cs)
- [src/Frontend/Logistics.Admin.Wpf/Views/Requests/RequestView.xaml](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Views/Requests/RequestView.xaml)
- [src/Frontend/Logistics.Admin.Wpf/Views/Requests/RequestView.xaml.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Views/Requests/RequestView.xaml.cs)
- [src/Frontend/Logistics.Admin.Wpf/Views/Requests/TransportRequestDetailWindow.xaml](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Views/Requests/TransportRequestDetailWindow.xaml)
- [src/Frontend/Logistics.Admin.Wpf/Views/Requests/TransportRequestDetailWindow.xaml.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Views/Requests/TransportRequestDetailWindow.xaml.cs)
- [src/Frontend/Logistics.Admin.Wpf/Views/Requests/TransportRequestEditorWindow.xaml](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Views/Requests/TransportRequestEditorWindow.xaml)
- [src/Frontend/Logistics.Admin.Wpf/Views/Requests/TransportRequestEditorWindow.xaml.cs](C:/Project/Logistics/src/Frontend/Logistics.Admin.Wpf/Views/Requests/TransportRequestEditorWindow.xaml.cs)
- [tests/Logistics.Admin.Wpf.Tests/RequestStopLocationSelectionTests.cs](C:/Project/Logistics/tests/Logistics.Admin.Wpf.Tests/RequestStopLocationSelectionTests.cs)
- [tests/Logistics.Admin.Wpf.Tests/TransportRequestApiClientTests.cs](C:/Project/Logistics/tests/Logistics.Admin.Wpf.Tests/TransportRequestApiClientTests.cs)
- [tests/Logistics.Admin.Wpf.Tests/TransportRequestEditorValidationTests.cs](C:/Project/Logistics/tests/Logistics.Admin.Wpf.Tests/TransportRequestEditorValidationTests.cs)
- [tests/Logistics.IntegrationTests/Authentication/AccessPolicyRegressionTests.cs](C:/Project/Logistics/tests/Logistics.IntegrationTests/Authentication/AccessPolicyRegressionTests.cs)
- [tests/Logistics.IntegrationTests/TransportRequests/PaginationTests.cs](C:/Project/Logistics/tests/Logistics.IntegrationTests/TransportRequests/PaginationTests.cs)
- [tests/Logistics.IntegrationTests/TransportRequests/TransportRequestPostgreSqlTests.cs](C:/Project/Logistics/tests/Logistics.IntegrationTests/TransportRequests/TransportRequestPostgreSqlTests.cs)
- [tests/Logistics.UnitTests/Logistics.UnitTests.csproj](C:/Project/Logistics/tests/Logistics.UnitTests/Logistics.UnitTests.csproj)
- [tests/Logistics.UnitTests/Persistence/SqlSchemaReference.cs](C:/Project/Logistics/tests/Logistics.UnitTests/Persistence/SqlSchemaReference.cs)
- [tests/Logistics.UnitTests/TransportRequests/DraftValidationTests.cs](C:/Project/Logistics/tests/Logistics.UnitTests/TransportRequests/DraftValidationTests.cs)
- [tests/Logistics.UnitTests/TransportRequests/InputBoundaryTests.cs](C:/Project/Logistics/tests/Logistics.UnitTests/TransportRequests/InputBoundaryTests.cs)
- [tests/Logistics.UnitTests/TransportRequests/LocationReceiptTests.cs](C:/Project/Logistics/tests/Logistics.UnitTests/TransportRequests/LocationReceiptTests.cs)
- [tests/Logistics.UnitTests/TransportRequests/SubmissionValidationTests.cs](C:/Project/Logistics/tests/Logistics.UnitTests/TransportRequests/SubmissionValidationTests.cs)
