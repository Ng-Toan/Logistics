# LOG-36 — tối ưu phương án tham chiếu

Tiếp nối [retry/guard/thẻ WPF](AI_RELIABILITY_CARDS_20261209.md). Branch `feature/shared-depot-route-planning`, HEAD `9b6f51ba349e26b2b71a8d325f220e31df2acd56`. Giữ toàn bộ working tree có sẵn; diff Git bao gồm cả các phần trước task. Không stage, commit, push, PR, merge, đổi branch, migration hoặc database ứng dụng.

## Bằng chứng trước sửa

Thêm `ReferencedOptimizeMustCompareSelectedRouteInsteadOfCloningIt` trước khi sửa production. Build fixture riêng thành công; chạy trên binary nghiệp vụ cũ: **0 pass, 1 fail**, đúng assertion “Optimize must actually call the shared route comparison for a reference.” TRX `location-cards_net10.0_20261209195526.trx`.

Nguyên nhân: early return khi có reference đưa mọi thao tác vào nhánh dùng lại tuyến/thử giờ/Drivers; nhánh đó bỏ qua SuggestOrder. Đồng thời schema MCP của checkout hiện tại còn chặn Optimize + scenarioId và preview + suggestOrder + scenarioId. Vì vậy ca đỏ chứng minh lỗi calculator trực tiếp; không tuyên bố tổ hợp này đã đi qua schema hoặc lỗi đã tái hiện trên Gemini thật.

## Cách sửa

- [AiScenarios](../src/Backend/Logistics.Infrastructure/Trips/TripPlanningService.AiScenarios.cs): tách kiểm/đọc tham chiếu thành `ResolveReferencedManifest`. Kiểm nguồn, version/fingerprint, policy, Kho, danh sách điểm và căn cứ hiện hành trước khi chọn thao tác. Chỉ nhánh không SuggestOrder mới dùng lại tuyến trực tiếp. Optimize đi qua cùng `RouteSuggestionService.SuggestObservedAsync` như tối ưu thông thường.
- So sánh từ **thứ tự và giờ phương án được chỉ định**; lookup key theo StopId thay vì zip nhầm points gốc với manifest đã đổi thứ tự. Baseline của lần so sánh dùng thứ tự/giờ đã chọn; không quay về mốc gốc của proposal/request. OriginalStartAt/OriginalDesiredDeliveryAt vẫn giữ riêng để đối chiếu yêu cầu khách. Giờ thử được kế thừa trong Overrides.
- Sau so sánh, bộ tính chung tính thời gian cho tuyến kết quả. Không tìm được tuyến tốt hơn vẫn phải có kết quả Route/Matrix thật trước khi giữ thứ tự. Phạm vi so sánh từ Kho qua các điểm, chặng xuất phát tách riêng khỏi service legs; dự phòng 30 phút một lần. Không đổi solver, công thức xử lý hàng hoặc weight-only.
- `OptimizationOutcome`: NotRequested / Completed / Incomplete; `ComparedScenarioId` chỉ rõ căn cứ so sánh. Đây là metadata JSON thêm, đọc được payload cũ; không migration. Tuyến hiện tại Calculated không còn là bằng chứng tối ưu Completed. Provider lỗi/chặng sai/thiếu căn cứ sinh cảnh báo OptimizationIncomplete; không công bố giữ thứ tự như tối ưu thành công. Tham chiếu chưa có tuyến/mốc thực hiện đã xác minh không tự quay về nguồn gốc để tính thay.
- Optimize + Drivers: tối ưu một lần, rồi dùng bộ lọc ca và evaluator chung trên **đúng tuyến/giờ kết quả**. Không tự tối ưu lại một tuyến riêng cho mỗi tài xế trong lần đánh giá scenario này. Kiểm vị trí xuất phát/nối chuyến của tài xế vẫn dùng căn cứ thật và các điều kiện cứng. Helper tối ưu theo tài xế được chỉ định vẫn giữ, không sửa công thức nghiệp vụ của nó.
- [MCP schema](../src/Backend/Logistics.Infrastructure/AiAssistant/Mcp/AiToolCatalog.cs), [analysis tool](../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Analysis.cs) và system instruction đồng bộ khả năng Optimize tham chiếu; nhiều phương án không rõ được hỏi lại. Tham chiếu cụ thể sai không được thay bằng phương án gần nhất.
- [Guard](../src/Backend/Logistics.Application/AiAssistant/AiAnalysisTurn.cs) kiểm bằng kết quả backend: action Optimize được chấp nhận không đủ để nói đã tối ưu. Tác vụ kết hợp cần cả chứng cứ tối ưu lẫn tài xế. Recovery vẫn tối đa một lần trong budget hiện có, không thêm model phân loại hoặc tăng số vòng.
- [Thẻ WPF](../src/Frontend/Logistics.Admin.Wpf/ViewModels/AiTimePlanCard.cs): giữ bố cục có cấu trúc, thêm nhãn căn cứ giờ của phương án được chọn. Phần chính không lộ UUID; kỹ thuật có ID so sánh. Khi Incomplete, kết luận/badge nói chưa tối ưu, không dùng kết luận thời gian tuyến cũ làm kết luận tối ưu thành công.

Mọi thao tác phân tích chỉ thêm kết quả/card vào hội thoại. Không áp dụng thứ tự vào payload, tạo nháp/chuyến, duyệt, phân công hay giữ lịch. Lịch sử/card cũ không bị ghi đè; thao tác ApplyPlanOrder/Confirm riêng giữ nguyên.

## Các chuỗi được kiểm

Các ca mới nằm trong [AiReferencedOptimizationTests](Logistics.IntegrationTests/AiAssistant/AiReferencedOptimizationTests.cs), cùng partial `AiPlanningGroupTests`; fixture dùng provider có hướng xác định, không gọi internet.

| Chuỗi | Assertion quan trọng |
|---|---|
| A. Calculate → Optimize(reference) | Matrix thực sự tăng; 1→2→3 thành 1→3→2; Route trước/sau, giờ hoàn tất và buffer đúng. Ca đỏ trở thành pass. |
| B. Không có tuyến tốt hơn | Đã gọi Matrix, Route có Improved=false, delta=0 rồi mới giữ thứ tự. Tối ưu lại tuyến đã tối ưu cũng lấy chính thứ tự đó làm OriginalOrder. |
| C. Thử giờ → Optimize | Nguồn gốc 08:00/giao 10:00; phương án được chọn 09:00/giao thử 12:00; sau Optimize vẫn 09:00/12:00, đối chiếu khách gốc vẫn 10:00; Baseline theo phương án đã chọn. |
| D. Optimize + Drivers(reference) | Tài xế có ca đáp ứng trên tuyến tối ưu; không tạo CandidatePlan đổi tuyến riêng từng người. Matrix chỉ của tối ưu được yêu cầu. |
| E. Optimize → Drivers | Plan JSON giữ nguyên, thứ tự/giờ không đổi, Matrix không tăng. Có thể gọi provider cho nối chuyến chung theo căn cứ tài xế. |
| F. Optimize → thử giờ | Legs và thứ tự giữ nguyên; đổi mốc giờ, Route/Matrix không tăng; occupied = completion + 30 phút. |
| G. Review | Không tăng Route/Matrix, không thêm card; PlanAction trỏ đúng scenario/card đã chọn. |
| H. Sai/lỗi thời | Version, fingerprint, source type, capacity policy, Depot sai bị từ chối trước provider; bổ sung kiểm xuyên MCP cho sai chat, stale payload, sai nguồn request/proposal. Không thay proposal hoặc tự chọn nguồn khác. |
| I. Timeout/chặng sai | Metadata Incomplete, không có Route so sánh thành công, giữ nguyên reference/legs/dữ kiện; không đánh giá tài xế như đã tối ưu. Kiểm thêm model cố báo thành công được sửa thành thông báo chưa hoàn tất, một tool call, một recovery. |
| J. Điểm/lô | Proposal giữ nguyên toàn payload trong các bước phân tích. Apply riêng mới đổi thứ tự; contact, token vị trí và liên kết lô theo ClientKey giữ đúng. Request đã lưu giữ thứ tự điểm trong database. |

Chuỗi C–G/J chạy cả nguồn Proposal chưa lưu và Request đã lưu. Request được tạo **rõ ràng bởi fixture** để kiểm nguồn đọc; không phải AI tự tạo. Không có trip/phân công phát sinh.

Fixture A ưu tiên thời gian theo solver hiện có: giữa các điểm 120 giây → 50 giây; chặng Kho 60 giây tách riêng, tổng so sánh 180 → 110 giây. Quãng đường có thể tăng (3000 → 3400 m), không thay tiêu chí tối ưu thời gian trước khoảng cách. Kiểm tổng Route = service legs + origin leg, không cộng hai lần.

## Môi trường và kết quả

Runner scratch `.artifacts/Run-WeightOnly.ps1` xóa environment tiến trình con, profile Testing trống; không đọc User Secrets, `.env` hoặc credential. Fake Gemini/HTTP/routing/matrix, không internet. Cluster test đã xác minh: `log36_ai_weight_only | log36_test | 55436 | D:/C#/Project/Logistics/.artifacts/volume-validation/ai-data`. Không dùng database ứng dụng. AGENTS database được đọc; không đổi schema/migration.

Các lệnh thực chạy qua PowerShell `-NoProfile -ExecutionPolicy Bypass` chỉ cho tiến trình runner, không sửa policy máy:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 BuildAi -Output ai-refinement-final
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 ResumeAi
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 TestCards -Output ai-refinement-final -Filter 'FullyQualifiedName~ReferencedOptimizeMustCompareSelectedRouteInsteadOfCloningIt'
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 Build -Output reference-optimize
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 TestCards -Output reference-optimize -Filter 'FullyQualifiedName~AiPlanningGroupTests|FullyQualifiedName~AiPreviewSchemaTests'
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 Test -Output reference-optimize -Filter 'FullyQualifiedName~Logistics.UnitTests|FullyQualifiedName~AiAssistantTests|FullyQualifiedName~AiConversationPresentationTests|FullyQualifiedName~Logistics.ArchitectureTests'
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 BuildAi -Output reference-optimize
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 BuildUi -Output reference-optimize
```

Đã ghi nhận: build 0 warning/0 error; nhóm lập kế hoạch/schema **41 pass/0 fail/0 skip** (TRX `location-cards_net10.0_20261209201139.trx`). Unit **771 pass/0 fail/1 skip** (probe Photon công khai); architecture **2 pass**. UI lượt đầu 37 pass/1 fail do fixture mới thiếu danh sách điểm cho Schedule; đã sửa dữ liệu fixture, kiểm lại hai ca nhãn/căn cứ so sánh **2 pass/0 fail** (`reference-optimize_net10.0_20261209201500.trx`). Không nới assertion hoặc sửa production để vượt lỗi fixture.

Kết quả chốt bổ sung:

| Lượt | Pass | Fail | Skip | Bằng chứng |
|---|---:|---:|---:|---|
| Guard/retry/lọc ca + sai chat/nguồn/stale + thông báo provider lỗi | 32 | 0 | 0 | `location-cards_net10.0_20261209201944.trx` |
| Bản chốt: thiếu căn cứ, có/không cải thiện, timeout/chặng sai | 5 | 0 | 0 | `location-cards_net10.0_20261209202138.trx` |
| Bản chốt: thẻ map/phiên bản/địa chỉ thay đổi | 2 | 0 | 0 | `location-cards_net10.0_20261209202214.trx` |
| Build solution chốt + API host metadata | Thành công | 0 error | — | 0 warning; `reference-delivery-build.log` |

Riêng tham chiếu InsufficientData được kiểm không gọi provider để tối ưu, giữ mốc thử trong Overrides và không thay bằng giờ gốc. Hai ca thông báo provider lỗi cố cho model nói “Đã tối ưu thành công”; guard sửa đúng một lần, cuối cùng chỉ công bố chưa hoàn tất, tổng một tool call và ba model logical calls. Không chạy lại thao tác tối ưu trong recovery đó.

Ca UI lỗi đã được sửa fixture và pass; không còn lỗi kiểm thử thuộc phạm vi đang mở. Không cộng số pass giữa các lượt có ca trùng. Unit TRX `reference-optimize_net10.0_20261209200652.trx`, architecture `reference-optimize_net10.0_20261209200628.trx`, UI lượt đầu `reference-optimize_net10.0_20261209200651.trx`. Skip Unit là probe internet có chủ ý. Không tuyên bố đã chạy toàn bộ nhóm AI/all solution tests xanh trên một binary cuối: hồi quy tập trung vào các đường bị ảnh hưởng; thay đổi production cuối chỉ chặn reference thiếu căn cứ và được kiểm cả nhánh có/không đủ căn cứ.

Các lệnh chốt thực chạy thêm:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 TestCards -Output reference-optimize -Filter 'FullyQualifiedName~OptimizeToolDoesNotReplaceAnInvalidExplicitReference|FullyQualifiedName~FailedOptimizationClaimIsRepairedFromBackendEvidenceWithoutRunningItTwice|FullyQualifiedName~AiAnalysisWorkflowTests|FullyQualifiedName~AiRetryWorkflowTests|FullyQualifiedName~AiRetryCheckpointTests|FullyQualifiedName~AiLocationCardRefreshTests'
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 Test -Output reference-optimize -Filter 'FullyQualifiedName~ReferenceComparisonNamesSelectedTimeBasisWithoutExposingItsIdInMainText|FullyQualifiedName~FailedOptimizationIsNotPresentedAsSuccessfulOrKeepingTheCurrentOrder'
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 Build -Output reference-optimize-final
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 TestCards -Output reference-optimize-final -Filter 'FullyQualifiedName~IncompleteReferenceCannotSilentlyFallBackToOriginalTimeOrOrder|FullyQualifiedName~ReferencedOptimizeMustCompareSelectedRouteInsteadOfCloningIt|FullyQualifiedName~NoBetterRouteIsKeptOnlyAfterARealComparison|FullyQualifiedName~OptimizationProviderFailureRetainsReferenceWithoutClaimingSuccess'
powershell -NoProfile -ExecutionPolicy Bypass -File .artifacts/Run-WeightOnly.ps1 TestCards -Output reference-optimize-final -Filter 'FullyQualifiedName~ThreeLocationConfirmationsRefreshTheSameCardsAndKeepDraftConfirmationExplicit|FullyQualifiedName~LocationConfirmationSurvivesUnrelatedEditButChangingItsAddressRequiresConfirmationAgain'
git diff --check
```

Filter theo tên file `AiLocationCardRefreshTests` trong lượt 32 không khớp tên class partial; vì thế hai ca backend map được chạy riêng bằng đúng tên method ở lượt 2 pass, không lấy một filter rỗng làm bằng chứng. UI retest solution có các test assembly không khớp filter, chỉ WPF có 2 ca chạy; không tính các assembly 0 test thành pass.

Log/TRX nằm dưới `.artifacts/volume-validation/`; binary chốt `.artifacts/reference-optimize-final/Release/net10.0/` và `net10.0-windows/`. Đã tắt cluster test sau kiểm tra. `git diff --check` sạch, index không staged. Không tự triển khai hoặc thay tiến trình ứng dụng đang dùng.

## Chưa xác minh và thử lại

Không có nghiệm thu Gemini/provider thật; không đọc log hoặc database ứng dụng. Test giả không chứng minh Gemini thật luôn chọn đúng tool. Không chạy lại toàn bộ dự án; chỉ build solution và các bộ bị ảnh hưởng. Không thay phiên backend/WPF đang chạy của người dùng.

Trên bản mới trong môi trường được phép: tạo bản xem trước đủ dữ kiện/map; Calculate A; thử giờ thành B; nhờ Optimize B rồi kiểm tài xế. Thẻ phải so sánh đúng B, giữ giờ thử và giờ khách gốc riêng. Nhờ Drivers rồi thử giờ tiếp: giữ tuyến, không tự tối ưu. Review dẫn về thẻ cũ. Thử provider không sẵn sàng: phải nói chưa hoàn tất tối ưu. Sửa proposal rồi dùng tham chiếu cũ: phải yêu cầu chọn lại, không tự tính thay. Chỉ thao tác Apply/Confirm riêng mới sửa thứ tự hoặc tạo nháp.
