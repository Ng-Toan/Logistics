# LOG-21 — Yêu cầu vận chuyển nhập thủ công

## Trạng thái

Backend/WPF có danh sách, chi tiết, tạo/sửa nháp, xác nhận vị trí qua API Admin và gửi duyệt.
Chưa hoàn tất nghiệm thu: adapter Map thật chưa có, migration chưa áp dụng, chưa chạy PostgreSQL
rollback/concurrency trên database test riêng và chưa thử desktop end-to-end ở phiên code này.
Không coi build/test InMemory là bằng chứng luồng database/Map thật đạt.

## Setup và chạy

Giữ cấu hình API/WPF, Docker, User Secrets hiện có. Không đưa secret vào Git. Xem authentication.md,
persistence.md, geospatial.md. Người vận hành cần review rồi **tự áp dụng** migration riêng:
`database/migrations/LOG-21_request_stop_location_confirmation.sql` vào đúng môi trường được phép.
Script không tự chạy từ startup/test. SQL nguồn chuẩn không bị sửa. Nháp cũ giữ NULL, phải xác nhận
vị trí trước khi gửi duyệt. Entity mới yêu cầu cột này; chưa áp dụng migration thì API đọc/lưu điểm
sẽ lỗi thiếu cột, vì vậy không coi môi trường hiện tại đã sẵn sàng chỉ sau build.

```powershell
dotnet run --project src/Backend/Logistics.Api --launch-profile http
```

Terminal khác:

```powershell
dotnet run --project src/Frontend/Logistics.Admin.Wpf
```

Đăng nhập Admin → Yêu cầu vận chuyển. Lọc/tìm kiếm bằng cách nhập tiêu chí rồi bấm Làm mới;
Trang trước/sau lấy dữ liệu từ server (25 dòng/trang), không chỉ lọc danh sách đã tải.

## API/DTO

| Method | URL | Nội dung |
|---|---|---|
| GET | /api/transport-requests?page=1&pageSize=25&search=...&status=Draft&customerId=... | Items, TotalCount, Page, PageSize |
| GET | /api/transport-requests/{id} | root, stops, cargoLots, Customer, xác nhận từng điểm |
| POST | /api/transport-requests | CreateTransportRequestDraftRequest |
| PUT | /api/transport-requests/{id} | UpdateTransportRequestDraftRequest, RowVersion bắt buộc |
| POST | /api/transport-requests/location-confirmations | hành động Admin xác nhận vị trí, trả signed receipt và trạng thái vùng |
| POST | /api/transport-requests/{id}/submit | SubmitTransportRequestRequest, RowVersion bắt buộc |

Mọi route AdminOnly. PageSize tối đa100 là giới hạn vận hành của response, không phải giới hạn
số điểm/lô nghiệp vụ. Query status dùng tên enum như Draft/PendingReview. Thứ tự danh sách
CreatedAt DESC, Id DESC. Count và trang lấy bằng hai câu truy vấn: không cam kết snapshot
phân trang khi có dữ liệu mới xuất hiện giữa hai câu.

RequestStopInput dùng ClientKey Guid không rỗng/trùng trong payload, Id nullable của điểm đã lưu.
Response dùng Id database ổn định; form tạo ClientKey phiên chỉnh sửa và ánh xạ Id↔ClientKey.
Không dùng số thứ tự/nhãn L1/G1 làm identity. Lô chọn PickupStopKey/DeliveryStopKey của đúng loại
điểm trong cùng payload, sau lưu dùng FK điểm cùng Request. Đổi thứ tự giữ nguyên identity.
PUT là snapshot đầy đủ: bỏ điểm/lô khỏi payload là yêu cầu xóa. RequestCode/CargoCode, trạng thái,
nguồn, tổng và RowVersion mới do server quyết định. Không nhập ID/version/thời gian tạo trong form.

Base TransportRequestDraftInput và child DTO/validator không phụ thuộc Excel/OCR; có thể dùng lại
cho module nhập sau này. Task này chỉ tạo Manual/Normal, không triển khai import.

Ví dụ chung: LOG-21-draft-example.json (2 pickup, 2 delivery, 3 lots, tổng170kg/1.7m³).
Đây là dữ liệu minh họa DTO, địa chỉ/tọa độ không phải xác nhận thực. Thay CustomerId bằng
Customer thực eligible; không có receipt nên ví dụ lưu Draft được nhưng không gửi duyệt được.

Xem LOG-21-validation-matrix.md về giới hạn nguồn chuẩn và tình huống âm. Schema cho Quantity
numeric14,3 (>0), bao gồm thập phân. Kg/m³ là **cả lô**, không nhân Quantity. Optional volume blank
là null, 0 không hợp lệ; declared blank=null, 0 hợp lệ. Không tự đặt max cho text/ghi chú.
Điện thoại theo đúng regex SQL. Trim trước validation/lưu. Header times nullable; chưa có nguồn
hiện tại xác lập quy tắc thứ tự chéo pickup/delivery nên không tự thêm. Khung giờ từng điểm phải
có đủ cặp và end>start. WPF yyyy-MM-dd HH:mm giờ Vietnam+7, API lưu UTC. Số dùng dấu chấm,
không hỗ trợ dấu phân cách hàng nghìn; dấu phẩy/overflow bị báo lỗi, không chuyển sai giá trị.

Nháp được rỗng nhưng hàng đã nhập phải đầy đủ theo constraint SQL; không chèn tọa độ0 thay
địa chỉ chưa xác định. Vùng được kiểm lại server; null/unavailable→503, ngoài vùng→OutsideWarning.
Nháp chưa có điểm trả NotEvaluated ở chi tiết (SQL root giữ default kỹ thuật IN_AREA do schema
không có UNKNOWN); không dùng default này làm bằng chứng đã kiểm vùng/đủ điều kiện gửi.

## Xác nhận và gửi duyệt

Admin bấm xác nhận trong Map thật → form gọi location-confirmations. API kiểm địa chỉ/tọa độ,
kiểm vùng và cấp receipt có chữ ký ràng buộc ClientKey/address/lat/lon/server timestamp.
Receipt dùng khóa dẫn xuất với purpose LOG21 riêng từ Jwt SigningKey hiện có; không thêm secret.
Khóa JWT thay đổi sẽ làm receipt chưa lưu mất hiệu lực; xác nhận đã lưu không bị mất do đổi khóa.
Receipt không chứng minh một nhà cung cấp đã xác thực địa điểm thực tế: đây là acknowledgement
của Admin được phân quyền. Không thể chứng minh sự kiện UI trước một Admin cố tình gọi API;
không nhận boolean/timestamp tự khai như bằng chứng chữ ký hợp lệ.

Khi lưu nháp, server kiểm receipt trước khi đặt LocationConfirmedAt. Nếu không có receipt mới,
giữ xác nhận cũ chỉ khi địa chỉ/tọa độ không đổi; thay vị trí xóa xác nhận. Mở lại đọc timestamp
đã lưu, không backfill giả. Gửi duyệt không nhận danh sách điểm/cờ/tổng của client; khóa Request,
kiểm Draft/Manual/Normal/version, khóa Customer và kiểm lại active/verified, đọc children,
kiểm đủ pickup/delivery/lot, links, dữ liệu và mọi điểm có timestamp; kiểm vùng và tính lại tổng,
rồi cập nhật PendingReview trong transaction. Gửi/sửa lại sau đó409. Lỗi trước commit rollback.

WPF Gửi duyệt lưu snapshot nháp trước, nhận ID/version rồi gửi cùng version. Hai request này
không phải một transaction: nếu submit bị validation lỗi, nháp đã lưu vẫn tồn tại và form giữ
thông tin/ID mới để sửa. Nếu lưu không có kết quả chắc chắn (mất kết nối/500...), chặn retry và
hướng dẫn kiểm tra danh sách trước; chưa có idempotency cho POST tạo nháp. Không retry ghi tự động.

## Giao tiếp form–Map: việc Toàn cần làm

Implement Services/Maps/IRequestStopLocationPicker.cs, đăng ký implementation trong App DI.
Tận dụng MapTest/MapMarkerBridge/assets và provider hiện có, không làm Map mới.
Đầu vào RequestStopLocationRequest:
- ClientKey của điểm đang chọn, StopType, Address, LatitudeText/LongitudeText hiện tại.
- Stops: tất cả điểm với ClientKey, PersistedId (nullable), loại, thứ tự, địa chỉ/tọa độ.
- CargoLinks: tên lô, PickupStopKey/DeliveryStopKey.
- ContextVersion: hash snapshot; phải giữ nguyên và trả lại cùng kết quả.

Toàn ánh xạ Guid form sang session identity một cách rõ ràng. Không dùng sequence làm ID.
Xác nhận trả RequestStopLocationSelection(ClientKey, Address, Latitude, Longitude, ContextVersion).
Hủy/đóng trả null. Chỉ trả sau hành động Xác nhận của Admin; không tự xác nhận bằng geocoding,
route hoặc kiểm vùng. Decimal cuối cùng phải <=6 số thập phân và miền lat/lon; nếu provider có
nhiều chữ số, hiển thị vị trí cuối cùng cho Admin trước khi xác nhận, form không tự làm tròn.

Form khóa chỉnh sửa trong lúc mở picker, kiểm ContextVersion/identity/snapshot và membership
trước khi áp dụng; lỗi/hủy không đổi dữ liệu. Map cần invalidation route/proposal khi địa chỉ,
tọa độ, thêm/xóa/thứ tự hoặc liên kết đổi. Không dùng route/proposal cũ với snapshot mới.
Nếu hỗ trợ, hiển thị tuyến dự kiến và links bằng dịch vụ routing hiện có; chỉ preview, không
lưu RoutePlan, tạo Trip hoặc điều phối. ILocationPicker hiện chỉ trả kết quả vị trí, không
nhận kết quả route để persist. Chưa có implementation thì nút báo rõ chưa tích hợp.

## Test

Không dùng database vận hành hoặc database team. Hai biến LOGISTICS_TEST_DATABASE và
LOGISTICS_LOG21_TEST_DATABASE được kiểm tra chưa cấu hình trong lần chạy; write tests đều skip.

```powershell
dotnet test tests/Logistics.UnitTests --no-restore
dotnet test tests/Logistics.Admin.Wpf.Tests --no-restore
dotnet test tests/Logistics.IntegrationTests --no-restore --filter "FullyQualifiedName~TransportRequests|FullyQualifiedName~AccessPolicyRegressionTests|FullyQualifiedName~Customers"
```

PostgreSQL LOG21 opt-in riêng: LOGISTICS_LOG21_TEST_DATABASE chỉ chấp nhận database test_log21_*.
Người phụ trách tự chuẩn bị database cô lập với SQL chuẩn/migration cần thiết và LOG21 migration,
kiểm SELECT current_database() trước, sau đó đặt connection string riêng trong terminal. Không
commit/print secret. Test không EnsureCreated/schema migration/DROP/TRUNCATE; fixture unique được
giữ lại, sequence có thể tăng. Tests real production services kiểm create/reopen/edit/submit,
chặn sau submit, hai writer, hai submit, edit-vs-submit, rollback root/children trước commit,
Customer unverified và thiếu xác nhận. Không đặt biến này trỏ vào database local/team.

Các tests còn lại gồm validation boundaries, receipt sai/forged/unavailable/outside, graph/reorder,
phân trang, middleware phân quyền, client lỗi HTTP/transport, chọn đúng điểm/hủy/late results,
WPF số mơ hồ/overflow/múi giờ underflow/giữ input khi lỗi. InMemory chỉ test query/policy, không
thay bằng chứng SQL constraint/transaction. Test WPF dùng fake HTTP/STA model; chưa thao tác
WebView2/desktop thật. Những lỗi dependency cảnh báo NU1902/NU1903 có sẵn được ghi nhận, không
nâng package ngoài task; Options trong UnitTests đã đổi 10.0.12→10.0.13 để khớp dependency
HealthChecks10.0.13, xử lý NU1605 khiến tests không restore được.

## Checklist nghiệm thu thực tế (chưa chạy đủ)

1. Áp dụng migration theo quy trình được phép, đăng ký adapter Toàn thật, chạy API/WPF, login Admin.
2. Tạo 2 pickup, 2 delivery, 3 lots có links khác nhau. Xác nhận từng vị trí trên Map, thử Hủy/sai
   phiên/kết quả muộn/lỗi provider; không dùng fake receipt thành công.
3. Lưu nháp → đóng/mở lại: đối chiếu địa chỉ/tọa độ/xác nhận/ID/links/totals.
4. Sửa số kg; đổi thứ tự; thử xóa điểm đang có lô (bị chặn), xóa điểm không dùng; lưu/mở lại.
5. Sửa địa chỉ/tọa độ: phải mất xác nhận; gửi duyệt bị chặn; xác nhận lại.
6. Gửi duyệt → danh sách/chi tiết PendingReview; API sửa/gửi lần nữa409.
7. Hai phiên cùng version: hai edit, edit-vs-submit, hai submit chỉ một thao tác commit.
8. Customer inactive/unverified/không tồn tại và caller không Admin đều bị chặn ở backend.
9. API lỗi/mất kết nối: dữ liệu giữ nguyên, hết trạng thái busy; không tự gửi POST lần2.

## Phần chưa xác minh

Adapter Map/route preview thực, PostgreSQL tests và desktop full flow chưa đạt evidence; không
đóng LOG21 trước khi chúng được thử. Các tài liệu leader ở đường dẫn Downloads trong chat cũ
không còn tồn tại trong lượt này; cần đối chiếu lại bản gốc khi team bổ sung, đặc biệt quy tắc
thời gian dự kiến chéo và nghiệp vụ vùng ngoài cảnh báo. SQL nguồn chuẩn không bị sửa.
