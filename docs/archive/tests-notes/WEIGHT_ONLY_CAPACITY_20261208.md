# Sức chở theo khối lượng — bàn giao 08/12/2026

Theo [quyết định phạm vi](../docs/decisions/2026-12-08-remove-volume-business-scope.md), hệ thống chỉ kiểm sức chở theo **tổng kg từng lô** và tải trọng xe. **Hệ thống không đánh giá hàng nhẹ nhưng cồng kềnh.** Không thay thế bằng kích thước kiện, loại đóng gói hoặc quy đổi kg/m³.

## Git và phạm vi diff

Giữ nguyên branch `feature/shared-depot-route-planning`, HEAD `9b6f51ba349e26b2b71a8d325f220e31df2acd56`. Workspace đã có nhiều sửa LOG-36/tuyến dùng chung trước task này; chúng được giữ lại. Không đổi branch, reset, stash, stage, commit, push hoặc cập nhật database đang dùng.

Diff hiện hành nằm trong working tree: `git diff --stat` / `git diff`, cộng các file mới chưa track. Số liệu diff toàn workspace bao gồm cả công việc có sẵn, không phải chỉ thay đổi bỏ thể tích. Các tài nguyên mới của phần này là mẫu Excel theo kg, test AI tương thích lịch sử và tài liệu bàn giao này. Thư mục `docs/` bị ignore theo cấu hình repository hiện có, nên tài liệu bàn giao đặt trong `tests/` để có thể review cùng diff mà không sửa quy tắc ignore.

## Đường nghiệp vụ hiện hành

- Thủ công/Excel/AI dùng chung validation yêu cầu, tổng kg và quy tắc gửi duyệt/duyệt. Không còn kiểm số dương, độ chính xác hoặc tổng thể tích. Số lượng, đơn vị, kg và giá trị khai báo vẫn được kiểm như trước.
- Bộ đánh giá tài xế chung chỉ phát `WeightCapacity`; không phát điều kiện `VolumeCapacity`, kể cả giả lập Passed. Thiếu thể tích hoặc thể tích lịch sử lớn hơn sức chứa xe không ảnh hưởng kết luận. Tài khoản, giấy phép, loại xe, ca, xung đột lịch, nối chuyến, nguồn Kho và quyền vẫn được kiểm độc lập.
- Giao bổ sung: nhập dòng, tạo/resize nháp, chuyển sẵn sàng, tạo chuyến, tính/áp dụng kế hoạch và phân công không yêu cầu thể tích. Nguồn Kho xác nhận, truy nguyên lô, lượng/kg khả dụng, giữ chỗ và nghĩa vụ gốc giữ nguyên.
- WPF bỏ trường/cột/tổng thể tích ở yêu cầu, trình sửa đề xuất, chi tiết, chọn yêu cầu tạo chuyến, giao bổ sung và thẻ AI. Không có hiển thị nghiệp vụ tương ứng trong mã ứng dụng Driver Web. Không thay đổi tài nguyên thư viện bên thứ ba.
- AI bỏ trường thể tích khỏi tool schema, dữ liệu model và graph dùng tính kế hoạch. Câu hỏi còn thiếu dựa vào validator chung. Các hành vi sửa liên hệ, xác nhận vị trí, tối ưu tuyến, Kho mặc định, giờ thử và xác nhận tạo nháp giữ nguyên.

## Tương thích và dữ liệu lịch sử

| Thành phần còn giữ | Vai trò và cách ngăn ảnh hưởng nghiệp vụ |
|---|---|
| `cargo_lots.volume_m3` / `CargoLot.VolumeM3` | Lưu trữ lịch sử, nullable. Lô mới không thu thập; chỉnh lô cũ giữ nguyên giá trị đã lưu. |
| `transport_requests.total_volume_m3` / `TotalVolumeM3` | Giữ schema NOT NULL/default 0. Hồ sơ mới dùng default lưu trữ; số 0 không đại diện một phép đo thực tế. Update/submit/approve không tổng lại hoặc ghi đè giá trị cũ. |
| `vehicle_types.maximum_volume_m3` / `MaximumVolumeM3` | Giữ dữ liệu/ràng buộc danh mục hiện có; không đọc để kiểm sức chở. Loại xe trả về client không còn serialize trường này. Không cần sửa danh mục xe. |
| Property thể tích trong read DTO, `CargoLotInput`, `RedeliveryLine`, import DTO và assessment AI | Tương thích payload/dữ liệu cũ, được chú thích legacy. Đầu vào thể tích không được dùng trong validation hoặc business writes. Trường đầu vào nullable/optional, client mới không cần gửi. Read DTO lịch sử không được dùng để suy ra sức chở hiện hành. |
| `VolumeM3Text` ở view model cũ | Chỉ đọc kho lưu trữ cho tương thích; không có control, validation hay field gửi từ form hiện hành. |
| Hash kế hoạch thời gian lịch sử | Giữ hash cũ để đối chiếu bằng chứng thời gian/nối chuyến đã lưu. Hash mới bỏ thể tích, thêm phiên bản sức chở; không tái sử dụng kết luận ứng viên cũ. |

Sửa proposal AI khớp `ClientKey` giữ lại giá trị lưu trữ cũ trong payload, nhưng model không nhận trường này và graph tính toán không dùng nó. Xóa một lô theo thao tác sửa hồ sơ được phép vẫn theo quy tắc xóa lô hiện có; không tự phục hồi lô đã bị người dùng bỏ.

Serialization trường legacy nullable trong payload lưu trữ được giữ ổn định, kể cả `null`, để không đổi fingerprint của proposal và khóa replay đã xác nhận. Trường này được bỏ riêng khi dựng payload cho model; không thay quy tắc hash/xác nhận để bỏ qua một nội dung không khớp.

Không sửa migration đã áp, schema reference, journal/checksum hoặc dữ liệu database đang dùng. **Không có migration mới cho thay đổi này.**

## Phiên bản kế hoạch và thẻ cũ

Chính sách thời gian/dự phòng vẫn là version 2 và vẫn cộng 30 phút. PostgreSQL hiện kiểm trực tiếp version này, nên không đổi version thời gian để biểu diễn thay đổi sức chở.

`PlanningPolicy.CapacityVersion = 2` biểu diễn sức chở chỉ theo kg, được gắn vào hash mới và `AiTimePlan.CapacityPolicyVersion`. Card cũ không có trường này mặc định version 1. Lịch sử vẫn đọc được, nhưng các scenario cũ không xuất hiện trong tập kế hoạch hiện hành; thẻ được trình bày hết hiệu lực, không trình bày lại lý do loại ứng viên cũ. Không được dùng thẻ đó làm tham chiếu hoặc áp dụng thứ tự. Cần tính lại theo dữ kiện hiện hành.

Validation đã lưu có phát hiện thể tích chỉ được lọc ở lớp trình bày/ngữ cảnh, giữ nguyên flag xác nhận và cảnh báo cần kiểm tra lại. Không sửa lịch sử hội thoại/audit, không tự xác nhận thẻ, không tự tạo nháp. Endpoint xác nhận vẫn kiểm lại nội dung, quyền, phiên bản và khóa idempotency trong transaction.

## Excel hiện hành

Tài nguyên mới: [TransportRequest_Excel_WeightOnly.xlsx](../resources/templates/TransportRequest_Excel_WeightOnly.xlsx). WPF tải tài nguyên mới qua tên file đóng gói đang dùng để giữ luồng tải mẫu. File [mẫu V1 lịch sử](../resources/templates/TransportRequest_Excel_V1.xlsx) không bị sửa byte.

Sheet Lô hàng mới có 9 cột; cột kg giữ nguyên. Phiên bản định dạng vẫn là 1 và parser map theo tên cột, nên cả mẫu mới và file cũ có cột thể tích đều đọc được. Parser bỏ qua toàn bộ giá trị của cột cũ, kể cả giá trị không phải số/công thức; các kiểm tra file, công thức ở cột còn dùng, kg và liên kết điểm vẫn giữ nguyên. Sheet Hướng dẫn giải thích ngắn việc tương thích này.

## Kiểm thử

Môi trường: profile Testing trống, không User Secrets/.env/credential thật; fake model/email/routing, không gọi Gemini hay dịch vụ bản đồ công khai. Hai PostgreSQL 18 mới, chỉ loopback:

- `127.0.0.1:55436`, user `log36_test`, database `log36_ai_weight_only`, cluster riêng dưới `.artifacts/volume-validation/ai-data`.
- `127.0.0.1:55433`, user `log31_test`, database `test_log31_execution`, cluster riêng có tên được guard `DepotPrecisionPostgreSql` xác minh.

Runner test xác minh database/user/port/data directory theo guard của repository trước khi ghi. Các test database khác không được bật. Không có cập nhật database ứng dụng.

Các bằng chứng chính:

- `AiWeightOnlyTests`: tạo/sửa/gửi duyệt không gửi thể tích, giữ nguyên lưu trữ lịch sử; model payload bỏ thể tích; card cũ hết hiệu lực, sửa proposal không xóa lưu trữ hoặc tự tạo nháp.
- `CompletedTripConnectionTests`: thiếu thể tích vẫn có thể Eligible; vượt thể tích lịch sử vẫn Eligible ở đúng tải kg, tăng kg vượt tải thì Ineligible; ca, tài khoản, giấy phép và nối chuyến vẫn có kiểm riêng.
- `ExcelParserTests`: đọc mẫu mới đã đóng gói và mẫu cũ, bỏ qua thể tích cũ mà không lệch kg/liên kết; vẫn kiểm lỗi kg/giá trị khai báo.
- `TripExecutionWarehouseBalanceTests` và `TripExecutionFulfillmentTests`: giao bổ sung không thể tích qua nguồn Kho/nháp/resize/sẵn sàng/chuyến/phân công, bảo toàn giữ chỗ và nghĩa vụ.
- WPF: form/payload/tổng chỉ kg, thẻ cũ không trình bày lý do m³ hoặc mở quyền phân công.

Kết quả kiểm lại trên bản cuối:

| Bộ kiểm | Pass | Fail | Skip |
|---|---:|---:|---:|
| Build Release toàn solution | Thành công, 0 warning | 0 error | — |
| Unit | 731 | 0 | 1 |
| WPF | 544 | 0 | 4 |
| Integration kiểm lại toàn bộ AI, căn cứ sức chở/nối chuyến và các ca PostgreSQL cần kiểm lại | 281 | 0 | 0 |
| Architecture (lượt đầy đủ, phần layering không đổi sau đó) | 2 | 0 | 0 |
| JavaScript map/Driver | 50 | 0 | 0 |

`git diff --check` sạch. Lượt integration kiểm lại cuối hoàn tất lúc 19:34 ngày 08/12/2026; TRX `weight-reviewed_net10.0_20261208193439.trx` trong `.artifacts/volume-validation/weight-reviewed-results/`. Cả bốn ca fail của lượt đầy đủ đều nằm trong lần kiểm lại cuối và đã pass; test giao bổ sung bảo toàn giá trị lịch sử cũng đã pass. Các bộ không chạy lại ngoài phạm vi đã có kết quả trong lượt đầy đủ; không cộng trùng số pass giữa các lượt.

Các lệnh đã thực chạy bằng runner cục bộ trong `.artifacts/Run-WeightOnly.ps1` (runner khởi chạy tiến trình với environment được xóa và profile Testing riêng):

```powershell
& ./.artifacts/Run-WeightOnly.ps1 Start
& ./.artifacts/Run-WeightOnly.ps1 Build -Output weight-final
& ./.artifacts/Run-WeightOnly.ps1 Test -Output weight-final
& ./.artifacts/Run-WeightOnly.ps1 Build -Output weight-reviewed
& ./.artifacts/Run-WeightOnly.ps1 Test -Output weight-reviewed -Filter 'FullyQualifiedName~Logistics.UnitTests|FullyQualifiedName~Logistics.Admin.Wpf.Tests|FullyQualifiedName~AiAssistant|FullyQualifiedName~CompletedTripConnectionTests|FullyQualifiedName~WeightOnlyRedelivery|FullyQualifiedName~Log32FinalDeliveryAtomically|FullyQualifiedName~FreshAndUpgrade_QuantityEvidence'
& ./.artifacts/Run-WeightOnly.ps1 Node
git diff --check
& ./.artifacts/Run-WeightOnly.ps1 Stop
```

Build dùng `dotnet build Logistics.sln -c Release --no-restore --disable-build-servers -m:1 -p:UseSharedCompilation=false` và output riêng. Test dùng `dotnet test Logistics.sln -c Release --no-build --no-restore`, cùng output, TRX logger và hang timeout 180 giây. Node chạy sáu file test map/Driver với DOM giả lập.

Lượt integration đầy đủ đầu tiên sau đồng bộ version ghi nhận 796 pass, 4 fail, 158 skip. Hai lỗi thuộc fixture/assertion mới (field chỉ có ở create contract và lý do chặn nối chuyến cần khẳng định đúng); hai lỗi ảnh do thư mục tạm của profile nằm trong workspace bị guard lưu ảnh từ chối. Đã sửa fixture/assertion và đặt TEMP/TMP test riêng ngoài repository; không sửa/nới guard lưu ảnh. Sau đó kiểm lại các ca lỗi và toàn bộ nhóm AI/unit/WPF trên bản cuối. Các thử nghiệm trước đó cũng đã phát hiện và giải quyết việc không được tăng time/buffer policy PostgreSQL khi thay chính sách sức chở.

Chưa kiểm thủ công trên tiến trình backend/WPF đang dùng; không gọi Gemini thật hoặc provider bản đồ công khai. Các test cần database opt-in khác, provider công khai hoặc màn hình preview riêng được skip có chủ đích. Bản build riêng không tự thay tiến trình ứng dụng đang chạy.

## Điểm dừng trước khi tiếp tục

Người dùng yêu cầu ghi lại tiến độ rồi dừng. Lượt test đang chạy vừa hoàn tất thành công trước khi dừng; không cần chạy lại chỉ vì thao tác dừng. Hai cluster PostgreSQL test được tắt, giữ dữ liệu test ở thư mục artifacts; không xóa dữ liệu hoặc sửa database ứng dụng.

Phần triển khai đã có trong working tree, build/test như bảng trên. Không stage/commit/push. Lần sau có thể tiếp tục từ việc review diff và test thủ công theo các bước dưới đây; không khởi động lại việc bỏ thể tích từ đầu. Nếu cần chạy lại database test, kiểm tra manifest `.artifacts/volume-validation/clusters.txt` và trạng thái cluster trước; không chạy lại bước tạo database một cách máy móc vì tên database đã tồn tại. Các helper/log/TRX nằm trong `.artifacts/volume-validation/` và runner cục bộ `.artifacts/Run-WeightOnly.ps1`.

## Kiểm tra tiếp sau khi người dùng cho tiếp tục

Đã đối chiếu lại branch/HEAD và working tree; không có chuyển branch hoặc ghi đè công việc có sẵn. Rà lại các tham chiếu thể tích trên backend/UI/AI: phần còn giữ thuộc read contract, persistence, payload lịch sử và nhận diện kết quả đã hết hiệu lực. Không phát hiện điều kiện sức chở m³ còn hoạt động trong lượt rà này.

Đã bổ sung kiểm tra trên cây control WPF: không còn nhãn m³/thể tích, binding ô nhập thể tích hoặc cột thể tích trong form yêu cầu, chuyến và giao bổ sung. Form yêu cầu còn kiểm ô kg dùng hơn 70% chiều rộng pane, tránh giữ lại khoảng trống của cột thể tích. Fixture render giao bổ sung đã bỏ thao tác nhập trường thể tích không còn tồn tại.

Build lại toàn solution thành công: 0 warning, 0 error. Kiểm thêm giao diện bằng cửa sổ/control WPF thực với API/model giả, startup cấu hình thật bị bỏ qua và HTTP bị chặn:

| Nhóm UI bổ sung | Pass | Fail | Skip |
|---|---:|---:|---:|
| Form yêu cầu, ba kích thước 1000×700 / 1280×800 / 1920×1080, các tab rỗng và có dữ liệu | 3 | 0 | 0 |
| Giao bổ sung: nguồn Kho, tạo nháp, sẵn sàng, hồ sơ và cửa sổ nhỏ | 1 | 0 | 0 |
| Chuyến/ứng viên: đủ điều kiện, vượt kg, thiếu căn cứ nối chuyến, phản hồi lỗi và lịch sử | 1 | 0 | 0 |
| Thẻ hội thoại AI ở chiều rộng 360 và 520 | 2 | 0 | 0 |

Đây là 7 ca kiểm thêm, có ca trùng bộ WPF đã pass trước đó; không cộng vào tổng trước như các test độc lập. Đã xem ảnh render của form yêu cầu, giao bổ sung ở cửa sổ nhỏ, ứng viên vượt kg và thẻ AI. Không có sửa production code ở lượt tiếp tục; thay đổi thêm chỉ thuộc kiểm thử UI và bàn giao.

Lệnh đã chạy:

```powershell
& ./.artifacts/Run-WeightOnly.ps1 Build -Output weight-reviewed
& ./.artifacts/Run-WeightOnly.ps1 Ui -Output weight-reviewed -Surface Request
& ./.artifacts/Run-WeightOnly.ps1 Ui -Output weight-reviewed -Surface Redelivery
& ./.artifacts/Run-WeightOnly.ps1 Ui -Output weight-reviewed -Surface Trip
& ./.artifacts/Run-WeightOnly.ps1 Ui -Output weight-reviewed -Surface Ai
git diff --check
```

TRX và ảnh ở `.artifacts/volume-validation/resume-ui/`; ảnh giao bổ sung ở `.artifacts/redelivery-ui/`. Hai cluster database test vẫn tắt, không cần bật lại vì production code không đổi và các bộ PostgreSQL đã có kết quả rõ ràng. Không đọc User Secrets/.env/credential thật, không chạy backend với database ứng dụng. Chưa xác minh bằng Gemini thật hoặc thao tác trên tiến trình ứng dụng đang dùng; các bước dưới đây là hướng dẫn kiểm khi chạy bản mới trong môi trường phù hợp. Diff vẫn chưa stage/commit/push.

## Test lại trên ứng dụng

1. Build/chạy lại backend và WPF bằng cấu hình phát triển sẵn có; bản build riêng không tự cập nhật tiến trình đang chạy.
2. Tạo nháp với số lượng, đơn vị, kg từng lô; xác nhận vị trí rồi gửi duyệt. Không có ô thể tích.
3. Tải mẫu Excel từ ứng dụng, nhập dữ liệu; thử lại file cũ có cột thể tích. Kiểm tra kg và điểm lấy/giao khớp.
4. Nhờ AI soạn hai lô, bổ sung kg còn thiếu, tính tuyến/ứng viên. AI không hỏi thể tích. Thử tải vượt kg và tài xế thiếu ca để thấy lý do chặn còn đúng.
5. Mở thẻ kế hoạch cũ và tính lại; chỉ xác nhận tạo nháp khi chủ động bấm trên bản hiện hành.
6. Từ nguồn Kho đã xác nhận, tạo/sửa giao bổ sung không nhập thể tích, chuyển sẵn sàng và lập chuyến; kiểm kg giữ chỗ và nghĩa vụ còn lại.
