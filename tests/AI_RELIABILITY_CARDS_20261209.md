# LOG-36 — retry, tác vụ phân tích và thẻ có cấu trúc

## Phạm vi và Git

Tiếp nối [điều phối phân tích](AI_ANALYSIS_ORCHESTRATION_20261209.md), không rà lại toàn dự án. Branch `feature/shared-depot-route-planning`, HEAD `9b6f51ba349e26b2b71a8d325f220e31df2acd56`. Working tree có nhiều phần LOG-36, Kho/tuyến và weight-only trước task; bảo toàn toàn bộ. Không stage/commit/push/PR/merge, đổi branch, migration hoặc database ứng dụng.

## Nguyên nhân và giới hạn bằng chứng

- **UI retry:** backend giữ từng attempt thành một turn để có audit. UI trước đây dựng một bong bóng User cho mọi turn, kể cả `Source=Retry, ParentTurnId=...`; vì vậy cùng nội dung xuất hiện lại. Nay chỉ ẩn bong bóng lặp trong chuỗi retry được server xác định, giữ mọi chi tiết xử lý và kết quả. Tin nhắn giống nhau do Admin gửi riêng vẫn là hai tin. Không đoán/xóa lịch sử từ chuỗi văn bản giống nhau.
- **Sai tác vụ:** `Observe` từng gán action model vào `Task`, khiến Calculate thay Drivers/Review có thể tự trở thành mục tiêu mới. Nay giữ mục tiêu, action thực tế và kết quả backend riêng; kiểm action trước khi gọi tool. Review bị gửi nhầm Calculate không gọi provider hay phát thẻ mới. Optimize + Drivers cần cả hai cờ tương ứng. Recovery dùng chung budget một lần, không có model phân loại riêng.
- **Hỏi mã:** guard từng dựa quá rộng vào việc có nguồn và các từ “cần/mã yêu cầu”. Nay phân biệt câu hỏi định danh hợp lệ với lời đặt điều kiện tạo nháp/mã trước khi phân tích; hồ sơ khác và nhiều phương án được hỏi lại.
- **Malformed lượt đầu:** trước khi chọn khách, lượt chưa có `draftContinuation`, nên malformed function call không vào nhánh phục hồi JSON dành cho soạn proposal. Đã thêm một lần sửa function call chưa thực thi trong budget sẵn có. HTTP 503 không bị biến thành malformed/schema/concurrency. Không tăng timeout, quota, số vòng tối đa hoặc tự retry ghi.
- **Kết quả đã lưu nhưng lượt lỗi:** retry kiểm checkpoint tool thành công và card/proposal còn cùng version/fingerprint; nếu có bản xem trước hiện hành thì chỉ trả lại tham chiếu đó, không gọi model/prepare lần nữa. Không tự xác nhận. Nếu nguồn đã đổi, không dùng checkpoint cũ.

Không có log thực đầy đủ của các lượt trong ảnh và không đọc key, User Secrets, `.env` hoặc credential. Vì thế **chưa xác minh nguyên nhân cụ thể của từng lượt thật** và chưa nghiệm thu độ ổn định Gemini thật. Các nguyên nhân trên được chứng minh bằng code và fixture cố tình gây lỗi. Thông báo chung trên ảnh không đủ để quy mọi lỗi cho Gemini.

## Ứng viên theo ca và bảo toàn nghiệp vụ

[Dịch vụ lập kế hoạch chung](../src/Backend/Logistics.Infrastructure/Trips/TripPlanningService.cs) lọc tài xế bằng ca đã công bố bao phủ `execution start → completion`, không dùng riêng giờ bắt đầu và không cộng buffer vào ca. Chuyển tham số sang UTC trước truy vấn PostgreSQL. AI gọi cùng đường đánh giá với `RequestCandidatesAsync`.

Trong tập có ca, vẫn kiểm tài khoản, giấy phép, loại xe/kg, lịch trùng và căn cứ nối chuyến. Thiếu mốc giờ trả InsufficientData. Người đã có điều kiện Failed không gọi provider mới cho nối chuyến/so sánh tuyến không cần thiết; không biến kết quả đó thành Eligible. Nối chuyến đã lưu vẫn được đọc theo quy tắc chung.

DTO tách **số người có ca**, **số đã đánh giá**, số ngoài ca, đáp ứng/không đáp ứng/chưa đủ căn cứ. Khi thiếu căn cứ Kho, số chưa đánh giá không bị diễn giải là không có người trong ca. Thẻ mặc định chỉ liệt kê ứng viên đáp ứng (tên/mã/xe/kg); người trong ca không đạt nằm trong expander đầy đủ, không cắt âm thầm. Ngoài ca chỉ có số lượng. Model nhận assessment không lặp CandidatePlan/ChainBasis từng người và được yêu cầu trả lời ngắn.

`DriverCandidateVersion=2` và metadata trong JSON hiện có làm kết quả đánh giá tài xế trước chính sách này hết hiệu lực. Không sửa audit/lịch sử hoặc dữ liệu database. Thời gian vẫn policy 2, buffer 30 phút cộng một lần; weight-only vẫn capacity policy 2. Không thêm hợp đồng/cọc hoặc yêu cầu tạo nháp cho phân tích.

## UI

- [Thẻ phương án](../src/Frontend/Logistics.Admin.Wpf/ViewModels/AiTimePlanCard.cs): nhãn bắt đầu bốc, hoàn tất dỡ, hết chiếm lịch; metric riêng; điểm xuất phát tham chiếu và cảnh báo khác với vị trí tài xế; timeline từng điểm, địa chỉ đầy đủ mở rộng; so sánh rút gọn tên, làm tròn giờ/phút chỉ khi hiển thị. Kỹ thuật/hash ở expander.
- [Thẻ xem trước nháp](../src/Frontend/Logistics.Admin.Wpf/ViewModels/AiDraftPreviewCard.cs): giờ khách mong muốn riêng, mỗi điểm/liên hệ/vị trí một nhóm, mỗi lô có số lượng/đơn vị/kg và liên kết theo ClientKey ổn định. Thiếu kg ghi tổng chưa đầy đủ. Lỗi đặt gần điểm/lô, lỗi chung và cảnh báo còn hiển thị. Không có m³.
- [WPF XAML](../src/Frontend/Logistics.Admin.Wpf/Views/AiAssistant/AiAssistantPanel.xaml) dùng binding/ItemsControl từ DTO, không dùng model dựng thông số hoặc một TextBlock ghép cả hồ sơ. Giữ nút áp dụng thứ tự, xác nhận riêng, sửa/để sau và mở biên nhận. Trạng thái hết hiệu lực không hiển thị số liệu như kết quả đang dùng.
- [Timeline](../src/Frontend/Logistics.Admin.Wpf/ViewModels/AiAssistantViewModel.cs) đọc trạng thái trước retry, lần theo retry mới nhất; giữ một form/card tại chỗ cũ. Chỉ lỗi cuối của chuỗi có nút retry. Không mất dữ kiện hoặc lựa chọn khách.

## Môi trường và kiểm chứng

Runner scratch dùng profile Testing trống, xóa environment tiến trình con; không đọc nguồn bí mật. Fake model, HTTP và bản đồ. PostgreSQL riêng đã xác minh: `log36_ai_weight_only | log36_test | 55436 | .artifacts/volume-validation/ai-data`. Output build riêng, không thay tiến trình backend/WPF đang dùng.

Các lệnh thực chạy qua `powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1`:

```powershell
# Profile/env cô lập do runner thiết lập; không thay execution policy của máy.
... ResumeAi
... Build -Output ai-refinement
... Test -Output ai-refinement -Filter 'FullyQualifiedName~Logistics.UnitTests|FullyQualifiedName~Logistics.ArchitectureTests|FullyQualifiedName~Logistics.Admin.Wpf.Tests'
... TestCards -Output ai-refinement
... Build -Output ai-refinement-final
```

Build đầu bắt lỗi thiếu using EF; đã sửa. Hồi quy đầu: unit 763 pass/2 fail/1 skip (hai ca mới phát hiện thiếu sự kiện recovery khi action sai); WPF 553 pass/0 fail/4 skip; architecture 2 pass. AI 244 pass/18 fail: 10 ca MVC thiếu metadata `.deps.json` ở output scratch, một kỳ vọng số call cũ sau thêm repair, hai ca mới kiểm recovery, một ca viết tắt bị guard quá hẹp và các ca vướng UTC/query mới. Đã sửa nguyên nhân tương ứng, giữ test và đổi ca ngoài ca sang kiểm chính sách mới. Runner tái tạo metadata API sau build solution để tránh xung đột output scratch chung; không sửa cấu hình sản phẩm để che lỗi harness.

### Kết quả chốt

| Bộ kiểm | Pass | Fail | Skip | Bằng chứng / giới hạn |
|---|---:|---:|---:|---|
| Build solution + metadata API | Thành công | 0 error | — | 0 warning; `ai-refinement-delivery-build.log` |
| Unit | 767 | 0 | 1 | TRX `ai-refinement-final_net10.0_20261209190530.trx`; skip probe Photon công khai |
| Architecture | 2 | 0 | 0 | TRX `ai-refinement-final_net10.0_20261209190506.trx` |
| UI hội thoại sau sửa guard/policy | 36 | 0 | 0 | TRX `ai-refinement-final_net10.0_20261209190529.trx` |
| UI render chốt sau chỉnh địa chỉ | 7 | 0 | 0 | `resume-ui/Ai/ui-Ai.trx`; WPF thật/dữ liệu giả; BuildUi 0 warning/0 error |
| AI toàn bộ | 261 | 1 | 0 | 262 ca, TRX `location-cards_net10.0_20261209190927.trx`. Ca mới sai fixture giờ ca, không phải assertion nghiệp vụ. |
| Nối chuyến / tuyến chung | 42 | 2 | 0 | 44 ca, TRX `location-cards_net10.0_20261209190911.trx`. Hai ca cũ gọi Single sau truy vấn đã lọc người ngoài ca. |
| Kiểm lại ca mới và ba biến thể giải thích ca | 4 | 0 | 0 | TRX `location-cards_net10.0_20261209191214.trx`; giữ kiểm tra evaluator giải thích Failed/Passed và thêm kiểm tra query loại ngoài ca |

Toàn bộ 262 ca AI và 44 ca nối chuyến/tuyến chung đã có kết quả pass qua các lượt trên; **không tuyên bố có một lượt đầy đủ tất cả xanh trên binary cuối**. Sau full run chỉ sửa test fixture ca đúng ràng buộc (MORNING 06–14, AFTERNOON 14–22) và cách gọi evaluator để tiếp tục kiểm giải thích ngoài ca; BuildAi 0 warning/0 error. Không đổi production để vượt test, không xóa assertion/test hoặc nới constraint. Bộ WPF rộng trước đó 553 pass/4 skip vẫn được ghi riêng, không cộng trùng vào số ca chốt.

Ca PostgreSQL cuối chứng minh: ca sáng chỉ chứa mốc bắt đầu 14:00, không chứa toàn bộ thực hiện, bị loại khỏi tập; ca chiều phủ thực hiện thì vẫn đánh giá. Cùng 500 kg: xe tải 100 kg bị loại, xe 2500 kg có giấy phép hợp lệ đáp ứng, giấy phép hết hạn bị loại. Lô có thể tích legacy 99999, xe legacy 1 m³ không làm đổi kết quả. Dự phòng vẫn 1800 giây; occupied = completion + 30 phút. Ca shared evaluator khác kiểm thiếu lịch/nối chuyến, vị trí, employment, tải trọng và so sánh AI với RequestCandidatesAsync; quyền/stale/replay/rollback và xác nhận tạo một nháp nằm trong hồi quy AI đầy đủ.

Lệnh chốt bổ sung thực chạy:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 Build -Output ai-refinement-final
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 TestCards -Output ai-refinement-final
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 Test -Output ai-refinement-final -Filter 'FullyQualifiedName~Logistics.UnitTests|FullyQualifiedName~Logistics.ArchitectureTests|FullyQualifiedName~AiAssistantTests|FullyQualifiedName~AiConversationPresentationTests'
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 BuildUi -Output ai-refinement-final
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 Ui -Output ai-refinement-final -Surface Ai
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 TestCards -Output ai-refinement-final -Filter 'FullyQualifiedName~CompletedTripConnectionTests|FullyQualifiedName~SharedOriginPlanningTests'
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 BuildAi -Output ai-refinement-final
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 TestCards -Output ai-refinement-final -Filter 'FullyQualifiedName~DriverSetRequiresWholeExecutionShiftAndStillRejectsOverweightAndExpiredLicense|FullyQualifiedName~ShiftExplanationUsesExecutionAndOnlyPublishedOverlappingShifts'
git diff --check
```

Logs/TRX dưới `.artifacts/volume-validation/`. Output chốt `.artifacts/ai-refinement-final/Release/net10.0/` và `net10.0-windows/`. Đã kiểm DLL mới hơn source tương ứng trước chạy test. Thay đổi cuối chỉ WPF tên/địa chỉ điểm được rebuild và render riêng, không chạy lại toàn bộ backend đã có kết quả rõ.

### Ảnh đã render và mở kiểm tra trực quan

- [Xem trước nháp](../.artifacts/volume-validation/resume-ui/Ai/structured-draft-top.png) và [hàng hóa/thao tác](../.artifacts/volume-validation/resume-ui/Ai/structured-draft-bottom.png).
- [Phương án và timeline](../.artifacts/volume-validation/resume-ui/Ai/structured-plan-top.png), [tóm tắt tài xế](../.artifacts/volume-validation/resume-ui/Ai/structured-plan-bottom.png), [chi tiết mở rộng](../.artifacts/volume-validation/resume-ui/Ai/structured-plan-driver-details.png).
- [Thiếu kg](../.artifacts/volume-validation/resume-ui/Ai/structured-missing-top.png) và [lý do tại lô, không có nút xác nhận](../.artifacts/volume-validation/resume-ui/Ai/structured-missing-bottom.png).
- [Hết hiệu lực](../.artifacts/volume-validation/resume-ui/Ai/structured-stale-top.png).

Panel 360/420 px, không tràn ngang; composer luôn ở dưới. Thẻ chứa 12 tài xế trong ca (2 đáp ứng hiển thị ngoài, 10 lý do đầy đủ trong expander), ngoài ca chỉ số lượng. Ảnh được tạo từ fixture, không chứa hồ sơ người dùng thật.

API/JSON thêm `AiPlanDriver.WeightCapacityKg`, `AiPlanAssessment.ShiftCoveredCount`, `OutsideShiftCount`, `DriverPolicyVersion`; trường cũ vẫn đọc được. `AiTimePlan.IsCurrentPolicy` là property nội bộ tính toán, JsonIgnore, không bắt client gửi. Không có field legacy bắt buộc mới, migration hoặc thay schema. `git diff --check` sạch và index trống sau kiểm tra.

## Thử lại trên ứng dụng

1. Chạy backend/WPF mới trong môi trường được phép. Soạn yêu cầu, chọn khách, bổ sung kg, xác nhận map lần lượt: giữ một thẻ mỗi điểm, badge Đã xác nhận.
2. Nếu lỗi, mở chi tiết lượt để phân biệt HTTP/status/finish reason/tool error. Bấm kiểm tra và thử lại: một bong bóng User, giữ khách/dữ kiện, không có proposal/yêu cầu trùng. Bản xem trước đã lưu phải dùng lại thẻ đó.
3. Trước tạo nháp: tính/tối ưu, kiểm tài xế, xem lại. Review đi về thẻ cũ; câu hỏi hồ sơ khác được hỏi mã. Thiếu giờ/kg/vị trí phải hỏi đúng dữ kiện, không đòi mã cho proposal.
4. So sánh ca chỉ phủ đầu giờ với ca phủ hết thực hiện; vượt kg, giấy phép lỗi, lịch trùng và thiếu căn cứ nối chuyến vẫn chặn. Thẻ chỉ liệt kê ứng viên trong ca; mở chi tiết để xem lý do.
5. Sửa proposal làm phương án lỗi thời; không áp dụng thẻ cũ. Xác nhận tạo nháp riêng; replay phải mở cùng một NORMAL/DRAFT, không tạo thêm.

Chưa kiểm Gemini thật, database ứng dụng hoặc cập nhật ứng dụng đang chạy. Các ảnh là WPF thật dựng bằng dữ liệu giả, không phải ảnh nghiệm thu dữ liệu thật.
