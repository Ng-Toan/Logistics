> Cập nhật 29/10/2026: LOG-25 đã gom thành **một migration** `20261029_120001_LOG-25_manual_quotation_and_contracts.sql`, chưa áp dụng. Các đề xuất/trạng thái cũ bên dưới là lịch sử, không phải bằng chứng nghiệm thu. Theo chỉ đạo mới nhất không provisioning hoặc chạy PostgreSQL. Xem [manifest hiện hành](log25-migration-manifest.md).

# LOG-25 — nền dữ liệu và các quyết định còn mở

> Update 2026-10-23: C approved and implemented as review-only migrations.
> Latest C implementation, coordination and acceptance gates: [KAN-50 handoff](log25-kan50-implementation-handoff.md).
> Earlier pending-C statements below are historical; deposit integration remains unimplemented.


> Cập nhật chính thức 22/10/2026: các phần tiến độ bên dưới là lịch sử. Chính sách hiện hành và kết quả mới nhất xem [bàn giao kiểm thử](log25-part1-test-guide.md#chính-sách-đã-xác-nhận-và-kết-quả-mới-nhất--22102026). Hạn mặc định 168 giờ từ tạo nháp, round từng dòng AwayFromZero, chưa tính VAT đã được xác nhận. Chỉ migration CHECK làm tròn được duyệt; outbox chưa được duyệt.

## Phạm vi đã thống nhất

KAN-50 khảo sát/đề xuất nền hợp đồng, PDF, bằng chứng và điểm nối thanh toán.
Chưa triển khai tạo hợp đồng, xuất PDF, ghi nhận ký/từ chối, email sau ACTIVE.
KAN-51–52 triển khai báo giá thủ công và phản hồi khách hàng. Không dùng Map.
SĐT từ Customer chỉ được hiển thị; không sửa Customer hoặc thêm trường liên hệ báo giá.

## Manifest migration đã duyệt

1. Schema chuẩn `database/reference/logistics_schema_reference.sql` giữ nguyên.
2. Các migration hiện có của LOG-21/LOG-23/LOG-17 tiếp tục theo thứ tự tài liệu riêng.
3. `database/migrations/20261029_120001_LOG-25_manual_quotation_and_contracts.sql`: bỏ NOT NULL của
   `quotations.pricing_rule_id`. Không phụ thuộc cột mới từ migration khác; giữ FK RESTRICT.
   Dữ liệu cũ không đổi. Không tạo bảng giá giả. Chỉ áp dụng thủ công sau review.

Không có script rollback nullable PricingRule. Nếu cần khôi phục NOT NULL sau này,
phải review dữ liệu và thiết kế thay đổi riêng; không xóa báo giá hoặc gán bảng giá giả.
Metadata test không chứng minh PostgreSQL đã áp dụng.

Ảnh hưởng: entity Quotation, EF mapping, DTO chi tiết và read service nhận bảng giá
nullable. Đã tìm tham chiếu `PricingRuleId` và `PricingRule` trong src/tests; chưa có
module ghi báo giá cũ. Client dùng DTO mới phải chấp nhận hai trường null. ID có nhập
vẫn cần kiểm tồn tại khi triển khai write service, không chỉ Range trong DTO.

## Ma trận validation bước đầu

| Trường/thao tác | Nguồn | Backend hiện tại | WPF | Test |
|---|---|---|---|---|
| Request | KAN-51: NORMAL, APPROVED, còn hợp lệ | DTO kiểm ID dương; write guard chưa có | Chưa làm | Chưa kiểm eligibility |
| Bảng giá | KAN-50, phê duyệt nullable | DTO/mapping nullable; read null-safe | Chưa làm | Tính tiền có/không bảng giá; mapping |
| Mô tả | SQL varchar250, KAN-51 không trắng | Trim, Required, tối đa250 | Chưa làm | Trống/vượt250/trim |
| Số lượng | numeric14,3; >0 | Decimal, precision/range | Chưa làm | 0/âm/precision/overflow |
| Đơn giá | numeric18,2; KAN-51 >=0 | Decimal, precision/range | Chưa làm | Âm/precision/overflow |
| Thành tiền | SQL amount = quantity * unit_price | Calculator tính exact; báo Items[i].UnitPrice khi không biểu diễn 2 số lẻ | Chưa làm | Exact/midpoint/overflow/đúng dòng |
| Tổng | numeric18,2; gửi phải >0 | Calculator cộng dòng; chặn vượt schema; guard gửi chưa có | Chưa làm | Tổng đúng/overflow |
| Chiết khấu | KAN-51 không áp dụng | Chỉ chấp nhận0 | Chưa làm | Khác0 bị từ chối |
| Hạn | KAN-51 mặc định7 ngày, gửi phải còn hạn | DTO Required; clock/guard chưa triển khai | Chưa làm | Chưa kiểm |
| Dòng | ClientKey ổn định, sequence unique theo SQL | Chặn trùng khóa/ID/thứ tự | Chưa làm | Khóa trùng |
| SĐT nhập nếu có | Yêu cầu người dùng | Helper ASCII10 số bắt đầu0, trim ngoài | Hiện không có ô nhập mới | Helper; chưa có binding/API nhập SĐT |
| RowVersion/quyền/trạng thái | KAN-51–52 | Read API AdminOnly; write chưa có | Chưa làm | Chưa kiểm HTTP/concurrency |

Calculator/DTO chưa được nối endpoint ghi: test calculator không đồng nghĩa luồng lưu đã đạt.
Nháp có thể không có dòng; điều kiện ít nhất một dòng/tổng dương áp dụng bước gửi.

## Đề xuất tiền cần leader chốt

Hiện từ chối tích không biểu diễn đúng numeric18,2; không làm tròn âm thầm.
Ví dụ 0.125 ×100.01 =12.50125; 0.5 ×0.01 =0.005 cũng bị từ chối.
Đề xuất cần chọn explicit: làm tròn mỗi dòng đến2 số theo AwayFromZero hoặc ToEven
(midpoint 0.005 cho kết quả khác nhau), rồi cộng các dòng, hoặc cộng trước rồi làm tròn.
Không triển khai mặc định phương án nào. Nếu chọn round từng dòng cần thay CHECK exact
bằng biểu thức khớp thuật toán và kiểm thử PostgreSQL midpoint. PostgreSQL round(numeric,2)
không mặc nhiên tương đương ToEven. Thuế chưa được quy định; chiết khấu đợt này không có.
Nếu thêm sau này cần xác định cơ sở tính/thứ tự áp dụng, precision và migration riêng.

## Đề xuất nền hợp đồng cần duyệt (chưa sửa schema)

- Hiện `contracts.quotation_id` UNIQUE, EF WithOne; có unique(request_id,version_number).
  Nếu cho nhiều hợp đồng cùng quotation cần bỏ unique này và chuyển EF WithMany;
  giữ FK và các payment/audit/token vẫn tham chiếu đúng contract_id.
- Cần định nghĩa “hiện hành” trước khi chọn partial unique index theo request_id:
  chỉ ACTIVE hay gồm DRAFT/PENDING_CONFIRMATION? Cần quy tắc chuyển phiên bản nguyên tử.
  Không dùng việc tăng version để tự sửa hợp đồng ACTIVE.
- Snapshot: chốt nội dung pháp lý/các bên/địa chỉ/hàng/điểm/giá/điều khoản và thời điểm cố định;
  snapshot phiên bản không lấy trực tiếp Customer có thể thay đổi khi xuất tài liệu cũ.
- Đề xuất bảng tài liệu FK contract_id, mục đích EXPORTED_FOR_SIGNATURE hoặc SIGNED_EVIDENCE,
  storage key, tên/MIME/kích thước/hash, người/thời điểm tải lên và cố định.
  Bộ bằng chứng dùng quan hệ nhiều file theo cùng contract_id/phiên bản, không một đường dẫn duy nhất.
  Cần chốt storage/quyền đọc/quota/MIME/hash/retention và cách chống sửa tài liệu đã cố định.
- Cần thiết kế trường người/thời điểm ghi nhận ký, thời điểm xuất PDF và lý do từ chối.
  Giữ accepted_at là hoàn tất ký; sent_at chỉ thời điểm gửi email. Dữ liệu cũ không backfill bằng chứng giả.
- IdempotencyRequest đã có entity/mapping/table: cần contract chung về key/request hash/TTL,
  lock/retry/replay và lưu response trước khi nối command; không dựng cơ chế song song.
- Khiêm: chưa có chữ ký được leader duyệt cho lấy/tạo link cọc và đọc trạng thái theo contract.
  Chưa thêm public interface tự quyết định tên/DTO.

## Cần chốt tiếp cho KAN-51–52

- Quy tắc mã báo giá; cấp version và thời điểm supersede bản cũ.
- “Request còn hợp lệ” gồm điều kiện Customer và thời gian nào ngoài NORMAL/APPROVED.
- Mốc tính mặc định7 ngày; admin được chỉnh hạn đến mức nào.
- Gửi lại: giữ/đổi token, token cũ còn hiệu lực không; TTL không vượt hạn báo giá.
- “Bản cũ” khi tạo draft phiên bản mới đã mất quyền phản hồi hay chỉ khi gửi phiên bản mới.
- Replay cùng quyết định sau token hết hạn: trả kết quả cũ hay từ chối.
- Template email, URL public, giới hạn lý do nếu khác text schema.

## Kiểm tra bước đầu và cách mở giao diện

WPF: đăng nhập Admin → Báo giá. Trang đọc API thật, tìm/lọc rồi nhấn Tìm/Làm mới,
chọn dòng → Xem chi tiết → Sửa nháp đã xem (chỉ DRAFT).
Form sửa nháp hỗ trợ mô tả/số lượng/đơn giá, thêm/xóa dòng, ngày hết hiệu lực,
thành tiền dự kiến và tổng đã lưu. Nút Lưu nháp gọi PUT thật; lỗi giữ nguyên nội dung.
Chưa có tạo mới/gửi/phản hồi; nút tương ứng bị khóa và ghi lý do, không báo thành công giả.
Style chỉ nằm trong QuoteView; App.xaml.cs thêm DI typed client và ViewModel.
Client dùng Api:BaseUrl/auth handler hiện có, không thêm cấu hình hoặc secret.

Đã chạy unit DTO/calculator/guard thời gian với clock cố định và metadata EF;
HTTP test QuotationReadApiTests dùng GeoFactory đã kiểm tra InMemory/fake email;
WPF test QuotationListViewModelTests dùng fake client cho lỗi tải và chống tải đồng thời.
HTTP có/không bảng giá được kiểm tra, nhưng FK/NOT NULL thực tế phải thử PostgreSQL riêng.
Lần build HTTP đầu lỗi assets Driver Web thiếu SignalR.Client; restore đúng package đã khai báo
giải quyết lỗi, không thay package/project Driver Web.

Chưa kiểm PostgreSQL/transaction/trigger, WPF desktop hoặc email. Không coi skipped là đạt.

## Tiến độ tiếp tục ngày 22/10/2026

- Đã đọc `database/AGENTS.md`. Phương án nullable đã được người dùng duyệt rõ
  trong lịch sử phiên; chưa có bằng chứng migration đã áp dụng DB chung.
  Hai file LOG-25 cũ giữ nguyên tên/nội dung; chưa xác định đã phát hành hay chưa.
  Không tạo migration mới hoặc chạy SQL. Trước khi xử lý chúng cần xác minh phát hành
  và mã LOG/KAN dùng đặt tên theo leader; không tự đổi tên hoặc bỏ BEGIN/COMMIT.
- PUT `/api/quotations/{id}`: chỉ Admin; RowVersion bắt buộc; khóa quotation và request
  trong transaction READ COMMITTED, kiểm NORMAL/APPROVED/chưa xóa, chỉ sửa DRAFT.
  Form sửa giữ nguyên Request, mã và version; endpoint này không hỗ trợ chuyển một
  phiên bản sang Request khác. Chưa suy diễn chính sách tạo mã/version mới.
- Khi chọn PricingRuleId có giá trị: kiểm ID tồn tại. Không lấy giá tự động, không tạo
  bảng giá giả. Chính sách active/effective nếu cần còn chờ nghiệp vụ xác nhận.
- Hạn lưu nháp phải > created_at theo SQL; chưa ép tương lai cho nháp hoặc tự gán 7 ngày.
  Form giữ nguyên timestamp/offset nếu không đổi ngày; đổi ngày giữ giờ/phút của bản đã lưu.
  Gửi còn hạn vẫn là guard riêng, endpoint gửi chưa triển khai.
- ID dòng cũ phải thuộc quotation; ID được giữ. Thay đổi thứ tự dùng số thứ tự tạm dương
  chưa sử dụng trước khi gán thứ tự cuối để tránh UNIQUE tức thời. Tất cả trong một transaction.
  Tổng do server tính; ép UPDATE parent để tăng RowVersion kể cả chỉ thay đổi dòng con.
- Client dùng NoReplay cho PUT. Double-click bị chặn. Nếu response mất sau commit, retry
  RowVersion cũ phải conflict; client hướng dẫn mở lại kiểm tra, không tạo dòng/bản mới tự động.
  Chưa có cơ chế idempotency chung cho create/send vì chính sách chưa được duyệt.
- WPF chỉ hiển thị SĐT Customer, không có ô sửa SĐT nên không sửa module Customer;
  test helper SĐT không phải bằng chứng đã có API/binding nhập SĐT mới.

### Ma trận validation bổ sung

| Quy tắc | Backend | WPF | Bằng chứng hiện tại |
|---|---|---|---|
| Mô tả trim, không trắng, <=250 | DTO và calculator | Kiểm trước lưu | Unit + WPF; desktop chưa thử |
| Số lượng numeric14,3 >0; giá numeric18,2 >=0 | DTO/converter/calculator | Parse exact chuỗi, dấu phẩy bị báo lỗi | Unit + HTTP + WPF (gán raw text tương đương binding/paste) |
| Tích cần >2 số lẻ/overflow | Báo Items[i].UnitPrice trước transaction | Báo tại dòng, không làm tròn | Unit + HTTP + WPF |
| Tổng overflow, không tin total client | Calculator + PUT gán lại tổng | Tổng đã lưu đọc response | Unit; chưa PG lưu thành công |
| Ngày không bị tự đổi sau mở/lưu | SQL rule expiry >created_at | Giữ timestamp chính xác nếu không sửa | WPF test |
| ID dòng sai quotation | PUT từ chối trước sửa dữ liệu | ID ẩn, gửi cùng dòng | Code; chưa PG |
| RowVersion/quyền | AdminOnly; token bắt buộc; stale conflict | Busy, giữ nội dung, không tự replay PUT | HTTP thiếu version/quyền + WPF; stale PG chưa thử |
| Hoán đổi dòng/rollback/concurrency | Transaction/lock/staging sequence | Không tạo lại bản khi retry | Chưa PostgreSQL, không coi đạt |

### Kết quả chạy lại

- WPF build: pass, 0 warning/error.
- HTTP QuotationReadApiTests (InMemory/fake email): 13 pass, 0 fail, 0 skip.
- WPF Quotation* tests (fake API): 13 pass, 0 fail, 0 skip.
- Unit/schema tests: xem kết quả lượt chạy cuối trong chat; không cộng các lần chạy lặp.
- Không cấu hình LOGISTICS_LOG25_TEST_DATABASE trong phiên: chưa chạy PostgreSQL.
- Desktop/scaling/cửa sổ nhỏ: chưa thử; layout dùng min-size, grid và scrollbar nhưng cần QA thật.

### Bảng câu hỏi duy nhất còn chờ

| Quyết định | Hiện trạng | Phần phụ thuộc bị chặn |
|---|---|---|
| Mẫu mã và phạm vi version theo Request | Chưa có xác nhận | Tạo mới, tạo phiên bản chỉnh sửa |
| Mốc tính 7 ngày và giới hạn admin chỉnh hạn | 7 ngày có trong AC nhưng chưa chốt mốc | Default ngày cho tạo/gửi; sửa giữ dữ liệu hiện có |
| Lúc bản cũ bị chặn phản hồi | Chưa chốt tạo draft mới hay gửi mới | Supersede và public response |
| Gửi lại giữ/cấp token, vô hiệu hóa, lỗi email/retry | Chưa chốt | Send/resend, outbox và token |
| Làm tròn từng dòng/midpoint/tổng | Chưa chốt | Giữ CHECK exact, từ chối tích quá2 số lẻ tạm thời |
| Thuế, ý nghĩa còn hợp lệ bổ sung, active/effective bảng giá | Chưa chốt | Không tự thêm thuế/guard ngoài nguồn |
| Contract Khiêm, current contract, snapshot/tài liệu/idempotency | Chưa duyệt thiết kế chung | Nền mở rộng KAN-50; không xây chức năng hợp đồng/PDF |

## Cập nhật tiếp theo — mẫu mã đã được chốt

Mục này cập nhật tiến độ, thay thế dòng cũ "mẫu mã chưa xác nhận" ở bảng lịch sử phía trên.
Mẫu mã chính thức QUO-000001. Version báo giá theo Request; RowVersion không phải version nghiệp vụ.

### Chức năng và bằng chứng

| Task | Đã có | Chưa đủ nghiệm thu | Quyết định còn chờ |
|---|---|---|---|
| KAN-50 | DTO báo giá, nullable mapping, thiết kế nền mở rộng trong log25-kan50-design-proposal.md | PostgreSQL constraint, schema mở rộng và contract chung chưa duyệt/triển khai | Current contract, snapshot/tài liệu, idempotency, chữ ký Khiêm |
| KAN-51 | Danh sách/chi tiết, tạo/sửa DRAFT, chọn Request, sao chép bản chỉnh sửa, tính tiền server | Chưa desktop và PostgreSQL tạo/lưu/rollback/concurrency | Mốc mặc định7 ngày; phần eligibility bổ sung nếu có |
| KAN-52 | Guard độc lập, schema token/response hiện có được khảo sát | Chưa send/resend/public GET/POST | Mốc hạn, supersede, token và email outcome unknown |

- POST `/api/quotations`: yêu cầu hạn khai báo rõ; không tự giả định mốc7 ngày.
  Request NORMAL/APPROVED/chưa xóa/không parent được khóa rồi kiểm lại ở server.
  PricingRuleId nullable; nếu có ID thì kiểm tồn tại, không tự áp bảng giá.
- Mã dùng identity sequence quotations hiện có: reserve nextval, format QUO- + D6,
  INSERT OVERRIDING SYSTEM VALUE đúng ID đã reserve. Không cần sequence/migration mới,
  không có mã tạm. Sequence có khoảng trống khi rollback, không cam kết số liên tục.
  Nếu mã legacy trùng số/code hoặc sequence sai trạng thái, báo conflict, không tự reset/repair sequence.
- Version = MAX(version_number)+1 theo Request dưới khóa Request, không Count+1.
  UNIQUE(request_id,version_number) là guard cuối; sửa DRAFT không tăng version nghiệp vụ.
  Tạo nháp mới chưa supersede hoặc sửa các bản cũ. ID dòng bản sao là ID mới.
- UI Tạo bản chỉnh sửa khóa Request nguồn và sao chép mô tả/số lượng/đơn giá/loại phí,
  không nhận ID dòng cũ hoặc áp bảng giá tự động; phải khai báo lại hạn.
- New POST bị mất response: UI giữ nội dung, khóa lưu lại và yêu cầu xem danh sách,
  không tự gửi lại. Đây không thay thế idempotency backend: client bên ngoài retry POST
  có thể tạo nháp khác; cơ chế replay xuyên phiên chờ thiết kế chung được duyệt.

### Cách thử hiện tại

Admin → Báo giá → Tạo báo giá → tìm/chọn Request NORMAL/APPROVED → chọn ngày/giờ/phút
hết hạn → thêm dòng → Lưu nháp. Đóng, Xem chi tiết, Sửa nháp, mở lại kiểm tra.
Tạo bản chỉnh sửa từ bản đã xem để thử bản mới; bản cũ vẫn giữ nguyên.
Nếu DB còn thiếu deleted_at hoặc nullable pricing_rule_id, phải đồng bộ schema đúng
quy trình được duyệt trước; không dùng tạo bảng giá giả để chạy qua.
Chưa chạy bất kỳ SQL/migration vào DB ứng dụng trong phiên này.

### Validation/bằng chứng bổ sung

| Quy tắc | Backend | WPF | Đã chạy / giới hạn |
|---|---|---|---|
| Mã QUO, version riêng, RowVersion riêng | Sequence/Request lock/unique; update không sửa VersionNumber | Trường hệ thống chỉ đọc | Formatter unit pass; PG allocation/concurrency chưa chạy |
| Request đủ điều kiện | Query eligible + kiểm lại trong transaction | ComboBox tìm kiếm/phân trang, không nhập ID | HTTP InMemory lọc sai state/type/parent/deleted pass |
| Nháp mới cần hạn rõ > thời điểm tạo | Server clock, không tự điền mặc định chưa chốt | Lịch + giờ/phút, clock test điều khiển được | WPF test không có default giả, thiếu dữ liệu không gửi pass |
| Lỗi nhập số, precision/tích/overflow | DTO/converter/calculator | Giữ raw input, báo dòng, preview không làm tròn | Unit/HTTP/WPF pass; chưa paste thật desktop |
| API thất bại hoặc kết quả create không rõ | Transaction; chưa idempotency create chung | Giữ input; không retry POST mù | WPF mock pass; server crash/commit mất response chưa PG |
| Snapshot bản chỉnh sửa | POST tạo rows mới, không UPDATE bản nguồn | Copy không giữ child ID, không tự điền hạn | WPF pass; PG lịch sử chưa kiểm |
| SĐT | Không có đầu vào SĐT báo giá mới | Chỉ đọc SĐT Customer | Helper ASCII test có; không tuyên bố API nhập SĐT đã có |

Kết quả lượt chạy mới nhất: Unit/schema54 pass; HTTP InMemory16 pass; WPF mock16 pass;
0 fail/0 skip trong các nhóm đã chạy. Không cộng test chạy lặp. Backend/WPF build thành công.
Không cấu hình PostgreSQL test riêng; transaction/constraint/concurrency chưa được xác minh.
Không gửi email thật, không sửa Docker/User Secrets/kết nối, không commit/push/merge.

### Chính sách cần người dùng duyệt (đề xuất, chưa áp dụng)

| Nội dung | Phương án đề xuất cụ thể | Ảnh hưởng |
|---|---|---|
| Mốc7 ngày | Từ tạo nháp; Admin chỉnh hạn rõ, resend không gia hạn | Phù hợp valid_until NOT NULL hiện tại; cần duyệt trước khi thêm default |
| Bản cũ mất quyền phản hồi | Khi bản mới được phát hành SENT nguyên tử với token/yêu cầu email; tạo nháp chưa vô hiệu | Cần định nghĩa SENT là phát hành, tách trạng thái giao email |
| Resend/token/outcome unknown | Giữ token còn hạn; không gia hạn; log Failed hoặc Unknown rõ; retry cùng phiên bản | Cần duyệt Unknown/state/retry/idempotency và schema nếu thiếu, không tự thêm enum |
| Tiền/thuế | Round mỗi dòng2dp AwayFromZero, cộng các dòng đã round; đợt này không chiết khấu, đề xuất chưa áp thuế | Cần duyệt cả quy tắc và migration CHECK; hiện vẫn từ chối tích không exact2dp |
