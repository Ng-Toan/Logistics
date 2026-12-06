# LOG-36 — tối ưu vòng model/tool và truy vết request Gemini

Branch `feature/LOG-36-admin-ai-assistant`, HEAD `12e5bb4e133a05b998695d63219f57a5da13d754`. Tiếp nối [báo cáo điều tra](LOG36_GEMINI_CALL_REVIEW_20261205.md), không làm lại cuộc rà soát. Giữ working tree để review, không stage/commit/push/PR/merge.

## Kết quả triển khai

- Đếm riêng logical generation và HTTP attempt, gồm lỗi/retry/hủy/timeout; có ID liên kết với turn/action. Metadata dùng lại JSON `ai_turns.invocations`, có checkpoint trong lúc lượt đang chạy.
- Tra cứu mặc định không tạo proposal/thẻ chọn. Lựa chọn làm rõ tra cứu chỉ đặt khách đang xem, không đổi khách của đề xuất. Khách đã xem không tự trở thành lựa chọn cho nháp.
- Backend phát thẻ cần Admin thao tác thì kết thúc turn `Waiting`, giải phóng lease/capacity, không gọi Gemini để nhắc lại thẻ. Tool phụ thuộc phía sau trong batch không chạy.
- Chặn tool lặp cùng canonical args/căn cứ trước handler; prepare không đổi giữ version, fingerprint và thẻ. Revalidation quyền/eligibility/receipt vẫn chạy khi cần.
- WPF phân biệt nguyên nhân lỗi, hiện trạng thái chờ bình thường; chi tiết kỹ thuật nằm trong expander “Chi tiết lượt xử lý”.

Không đổi provider/model/MCP/package, không tăng MaxModelCalls=6, MaxToolCalls=12 hoặc MaxContextChars=60000. Shared calculator, override giờ, owner/Admin, xác nhận NORMAL/DRAFT, chống trùng và transaction request/audit/receipt được giữ. Chưa làm thu gọn context tổng thể, catalog theo bước hoặc limiter RPM/TPM nhiều instance.

## Hợp đồng và lưu trữ

| Phần | Thay đổi |
|---|---|
| [search_customers schema](../../src/Backend/Logistics.Infrastructure/AiAssistant/Mcp/AiToolCatalog.cs) | Thêm `purpose` tùy chọn: Lookup mặc định; ClarifyLookup; SelectForDraft. Giữ query/page/allowlist; không thêm actor/requestId tùy ý |
| [workflow backend](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiWorkflow.cs) | Mục tiêu Lookup/Draft được lưu từ chỉ dẫn Admin tường minh và action đã kiểm. Phân biệt ViewedCustomerId trong workflow với SelectedCustomerId cho đề xuất; ChangeCustomer chỉ mở khi Admin yêu cầu đổi |
| [search/prepare handlers](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Workflow.cs) | Lookup chỉ trả dữ kiện cho phép xem; ClarifyLookup với một kết quả vẫn chỉ trả dữ kiện. Nhiều kết quả mới có thể phát thẻ làm rõ. SelectForDraft phải phù hợp Goal, ngữ cảnh và lựa chọn hiện hành; tìm lại khách đã chọn không phát thẻ mới |
| [prepare](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Tools.cs) | Từ chối prepare trong Goal Lookup. Khách đã xem chưa phải khách cho nháp: yêu cầu lựa chọn Draft riêng. Trả `interaction.state` đã kiểm: AwaitingCustomer/Location/Information/Confirmation |
| [orchestrator](../../src/Backend/Logistics.Application/AiAssistant/AiChatOrchestrator.cs) | AiChatResult có State/StopReason. Terminal interaction kết thúc ngay; không gửi tiếp contents chứa function ID chưa được trả lời. Tool còn lại được đánh dấu skipped, không tạo response giả. Metadata skipped bị giới hạn, batch lớn được ghi tổng số còn lại |
| [cards](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Cards.cs) | Payload có Purpose và ResumeModel. Lookup selection chỉ cập nhật Viewed; draft selection mới cập nhật Selected/proposal. Replay giữ key/hash và tối đa một continuation. Map hoặc đổi khách cho proposal đã có đủ thẻ chỉ refresh backend/UI, không gọi model để diễn đạt lại |
| [DTO](../../src/Backend/Logistics.Contracts/AiAssistant/AiAssistantContracts.cs) | AiTurnResponse thêm Details tùy chọn: turn/source/action/parent, counts, attempt IDs/status/error/duration, tool outcomes, stop reason, usage và UsageComplete. AiCardPayload bổ sung trường tùy chọn; đường HTTP hiện có giữ nguyên |
| [migration mới](../../database/migrations/20261205_180000_LOG_36_ai_turn_workflow.sql) | Thêm `ai_conversations.workflow jsonb`; backfill Goal Draft cho hội thoại có proposal. Mở check constraint AiTurn.Status cho Waiting. Không thêm bảng telemetry, không đổi bảng nghiệp vụ hoặc migration đã có |

Mục tiêu tối thiểu dùng bộ nhận chỉ dẫn tiếng Việt bảo thủ (soạn/tạo/chuẩn bị yêu cầu, tra cứu, đổi khách), không coi output model là quyền chuyển workflow. Hội thoại mới chưa có ý định soạn mặc định Lookup. Cách diễn đạt mơ hồ hoặc ngoài nhóm đã nhận cần Admin làm rõ; không tự suy ra quyền ghi. Form sửa đề xuất là thao tác Admin tường minh, đặt Goal Draft theo cơ chế hiện có.

Conversation cũ có proposal được backfill Draft; conversation chưa có proposal giữ mặc định Lookup. Không suy rằng mọi thẻ chọn khách cũ đều thể hiện ý định tạo yêu cầu, vì đó chính là lỗi của bản trước. Admin có thể nói rõ mục tiêu soạn trước khi dùng lựa chọn cho Draft. Dữ liệu, kết quả đã tạo và history cũ được giữ.

`Waiting` là trạng thái lượt AI, không phải trạng thái transport request/trip. Khi action giải quyết thẻ, lượt chờ gốc được đánh dấu đã xử lý; metadata Interaction liên kết action. Nếu cần AI tiếp tục thì có turn mới với Source=Action:SelectCustomer, ActionId=CommandKey, ParentTurnId=lượt phát thẻ. Nếu chỉ cần refresh thẻ thì không tạo turn/model call mới.

## Telemetry và lỗi

[AiInvocation/observation](../../src/Backend/Logistics.Application/AiAssistant/AiAssistantServices.cs) bổ sung ID/ordinal/time/code/size/usage. IAiModel giữ đường GenerateAsync tương thích; đường GenerateObservedAsync truyền observation tường minh, không dùng context ambient chia sẻ giữa turn. [GeminiModel](../../src/Backend/Logistics.Infrastructure/AiAssistant/Gemini/GeminiModel.cs) thực hiện cùng retry một lần như trước.

| Event | Ý nghĩa |
|---|---|
| TurnStart / Turn | Nguồn Message hoặc action continuation, action/parent, lý do dừng kể cả lỗi trước generation |
| ModelStart / Model | Một logical generation với CallId/ordinal, có record kết thúc cả khi Generate thất bại/hủy/timeout |
| HttpStart / Http | Một SendAsync đã khởi động, AttemptId/ordinal theo logical call, status hoặc loại lỗi, thời lượng, planned retry, RetryAfter và byte response quan sát được |
| RetryWait | Lý do RetryAfter hoặc DefaultBackoff, delay dự kiến và WaitMs thực đo; không nhầm planned retry với attempt thứ hai đã thật sự bắt đầu |
| ToolStart / Tool / ToolSkipped | Tên trong allowlist, ordinal/call correlation, code/outcome/duration/size, fingerprint nội bộ; skipped không tính như handler chạy lại |

Đếm HTTP theo HttpStart, không đếm số invocation Model hoặc GET WPF. Hủy trước gửi có **0 HttpStart**. Sau khi SendAsync bắt đầu, network/cancel/timeout vẫn có attempt; điều đó **không khẳng định Google đã nhận request**. ModelStart và event kết thúc dùng cùng CallId; các HTTP retry cùng CallId nhưng AttemptId khác.

Usage lấy trực tiếp các trường provider cung cấp: prompt/candidate/total/thought/cache khi có, thiếu giữ null. Không quy đổi ký tự thành token. DTO/UI tổng hợp usage đã nhận, đánh dấu UsageComplete=false nếu có phần chưa biết; không cộng đồng thời Http và Model để tính token hai lần. Usage trả trong phản hồi MAX_TOKENS vẫn được ghi trước khi từ chối dùng kết quả. Lỗi HTTP không đọc/log body có thể echo dữ liệu.

[Checkpoint](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Telemetry.cs) cập nhật riêng cột invocations bằng context/connection riêng, chỉ khi turn còn Processing và lease khớp. Không giữ transaction hay khóa conversation trong lúc chờ provider. Mỗi checkpoint giới hạn2 giây; lỗi đầu tiên tắt checkpoint còn lại của turn, không làm generation hoặc transaction nghiệp vụ thất bại. Kết thúc turn vẫn lưu đầy đủ metadata trong bộ nhớ theo đường hiện có. Đây là best effort giảm mất dấu khi process gián đoạn, không phải bảo đảm crash không mất event cuối.

Không log prompt, answer, raw arguments, payload khách, receipt, key hoặc bearer/header bí mật. Canonical args sắp khóa, chuẩn hóa số và default/trim của search; fingerprint HMAC dùng khóa ngẫu nhiên riêng mỗi turn, không lưu khóa và không dùng credential làm định danh. Unknown tool name không được chép tùy ý vào telemetry. Test canary kiểm không có dữ liệu cấm trong serialized invocations.

| Điều kiện | Mã mới/giữ và xử lý |
|---|---|
| 429, kể cả RetryAfter dài | ProviderRateLimited, giữ status/wait thật. Không kết luận daily quota đã hết từ status này |
| 502/503, kể cả RetryAfter >10s | ProviderUnavailable; giữ status/wait, không đổi thành quota. >10s không tự chờ hoặc tăng lượt retry |
| Network / timeout / caller cancel | Network / Timeout / Cancelled; attempt đã bắt đầu được lưu, không retry network exception |
| Giới hạn ứng dụng | ModelCallLimit, ToolLimit, ContextLimit tách riêng; không tăng ngưỡng |
| Response >256000 byte / finishReason khác STOP / JSON không hợp lệ | ProviderOutputLimit / IncompleteModelOutput / InvalidModelOutput |
| Tool output >24000 ký tự | ToolOutputLimit, kết thúc sớm; không tiếp tục lặp output lỗi tới model budget |
| Tool lặp không có tiến triển | NoProgress, kết thúc ở AwaitingInformation, không coi là hết quota |

WPF giữ Code gốc, không gom bốn limit thành Limit hoặc luôn đề nghị chia nhỏ yêu cầu. RetryAfter được hiển thị như thời gian provider đã trả ở phản hồi gần nhất, không bịa thời điểm hồi quota. Chờ thẻ không có error banner; không auto-retry message/action/write đã dừng. Request tạo nháp vẫn cần confirm endpoint và capability riêng.

## No-progress và proposal ổn định

Khóa lặp gồm tool name + canonical args + HMAC căn cứ liên quan. Căn cứ được đọc lại sau reauthorize: request RowVersion; proposal semantic fingerprint/validation/status; workflow/lựa chọn; candidate/current-customer RowVersion/eligibility; trạng thái hợp lệ của receipt. Không lấy riêng proposal.Version, ID phương án mới hay JSON output mới làm bằng chứng tiến triển. Query/page/payload/override hoặc nguồn thật đổi vẫn được chạy.

Lặp trong cùng batch bị chặn trước call tiếp; lặp vòng sau dừng sớm thay vì dùng hết6 model rounds. Khi đã phát card, không có model round tiếp theo. Cùng lỗi thiếu dữ kiện chưa có card có thể được model diễn đạt một lần; gọi lại giống hệt sẽ NoProgress. Tool output quá lớn dừng bằng đúng ToolOutputLimit.

Prepare vẫn ValidateAsync theo hiện trạng trước so sánh. Canonical payload hash và validation không đổi thì trả lại proposal, không tăng version, không phát card, không xóa plan/xác nhận. Payload hoặc validation có ý nghĩa đổi thì tăng version, vô hiệu kết quả/xác nhận và phát thẻ mới. Không cache quyền, eligibility hoặc receipt để bỏ revalidation.

## Số đo trước/sau

Baseline giữ tại [.artifacts/log36-gemini-review-20261205](../../.artifacts/log36-gemini-review-20261205/). Bằng chứng mới tại [.artifacts/log36-optimization-20261205](../../.artifacts/log36-optimization-20261205/), gồm [CSV đầy đủ](../../.artifacts/log36-optimization-20261205/before-after.csv), [bảng ca](../../.artifacts/log36-optimization-20261205/before-after.md), JSON metadata/status/tool order và TRX.

M=model generation; H=HTTP attempt; T=tool thực thi. Số là cộng dồn trong từng probe instance; không cộng các hàng 05/06/07 thành tiết kiệm độc lập. Script đã cập nhật purpose theo hợp đồng mới. Không phải A/B Gemini thật, không suy thành tỷ lệ tiết kiệm production. Token123/17 trong fake replies là dữ liệu giả lập, không phải token/cost thật.

| Ca | Thao tác/turn | M/H/T trước → sau | Version; tổng thẻ trước → sau | Kết thúc sau / ghi request |
|---|---|---|---|---|
| 01/02 service: chào/soạn mới thiếu dữ kiện | mỗi1/1 | 1/1/0 →1/1/0 | Không proposal,0 thẻ | Completed,0 request |
| 03 chỉ tra cứu | 1/1 | 2/2/1 →2/2/1 | Không proposal;1→0 thẻ | Completed,0 request; không đổi sang soạn |
| 03b làm rõ tra cứu khi đã có draft, sau đó yêu cầu đổi riêng |5 thao tác/3 turn sau | Sau3/3/2 | Sauv2,8 thẻ lịch sử,3 pending | Lookup không đổi khách draft; action đổi đúng khách không cần model paraphrase; ActionApplied |
| 04b tìm để soạn → chọn |2 thao tác chính/2 turn; sau còn replay kiểm trùng |3/3/1 →2/2/1 | Chưa proposal; sau1 thẻ đã chọn | Completed; replay thêm0 call/turn |
| 05a đã chọn rồi nhắn tiếp (cộng dồn) |4 thao tác/3 turn |4/4/1 →3/3/1 | Sau1 thẻ, không proposal | Lựa chọn/facts trong context,0 request |
| 05b cố ý tìm lại lựa chọn hiện hành (cộng dồn) |5 thao tác/4 turn |6/6/2 →4/4/2 | Sau vẫn1 thẻ, không phát lựa chọn mới | SelectedCustomerRetained;0 request |
| 06a đủ dữ kiện, thiếu Map |1/1 |2/2/1 →1/1/1 | v1/3 thẻ →v1/3 thẻ | AwaitingLocation,0 request |
| 06b prepare y hệt trong turn sau (cộng dồn) |2/2 |8/8/7 →2/2/2 | v7/21 thẻ →v1/3 thẻ | AwaitingLocation,0 request |
| 07c search/prepare phụ thuộc khi chưa chọn |1/1 |6/6/6 →1/1/1 | Không proposal;1 thẻ | AwaitingCustomer;2 tool phụ thuộc bị skip |
| 07d chọn xong model định prepare lặp (cộng dồn) |2 thao tác chính/2 turn; sau có replay |12/12/12 →2/2/2 | v6/19 thẻ →v1/4 thẻ | AwaitingLocation;0 request |
| 08a cùng tool/error vòng sau |1/1 |6/6/6 →2/2/1 | Không dùng DB | NoProgress |
| 08b cùng tool3 lần trong batch |1/1 |5/5/12 →1/1/1 | Không dùng DB | NoProgress trước handler thứ2 |
| 09a 503→200 function→200 text |1/1 |2/3/1 →2/3/1 | Không dùng DB | Completed;2 logical và3 attempt được liên kết đúng, không “tối ưu” mất lượt cần thiết |
| 09b/h 503 liên tục |1/1 |1/2/0 →1/2/0 | Không proposal | ProviderUnavailable; trước0 Model metadata, sau có1 Model Failed và2 Http |
| 09c/d/i/j 429/503 + thời gian chờ |1/1 | Số attempt không tăng | Xem JSON | 503 dài=Unavailable,429=RateLimited; wait được giữ |
| 10 replay/mất response/poll |3 lần gửi/replay,1 turn;10 GET |1/1/0 →1/1/0 |0 thẻ/request | Không tạo trùng; retry Failed bằng ID mới vẫn là turn mới có chủ đích |
| 11c tool output lớn |1/1 |6/6/6 →1/1/1 | Không dùng DB | ToolOutputLimit |
| 11a/b/d/e/f/g | Giữ giới hạn và history budget hiện hành | Xem CSV/JSON | Không tối ưu context | ContextLimit/ProviderOutputLimit/IncompleteModelOutput vẫn phân biệt được; Unicode context còn là giới hạn đã biết |

Baseline07d bổ sung truy vấn **chỉ số đếm** trên DB review cũ: hai conversation cùng pattern đều v6/19 thẻ/0 request; lưu [before-selection-counts.txt](../../.artifacts/log36-optimization-20261205/before-selection-counts.txt). Không lấy câu trả lời/payload/khách từ DB vận hành. Số thẻ là tổng lịch sử, có thể gồm thẻ Invalidated; pending count được ghi riêng trong JSON mới. Hàng thiếu số ở CSV là baseline không ghi số đó, không phải0.

Ca mới quan trọng: lookup duy nhất không ép clarification card; viewed→draft cần lựa chọn mới; lookup có nhiều kết quả không đổi SelectedCustomerId của draft; đổi khách thật mới sửa proposal. 04c chứng minh lựa chọn giữ nguyên khi continuation503 thất bại; replay không gọi model lại. Telemetry-before-send cancel có0 HTTP; after-send cancel/timeout có1; checkpoint đọc được từ context khác lúc fake provider còn chờ. Usage thiếu giữ null; canary kiểm không có dữ liệu cấm. Boundary test dùng giới hạn thấp hơn để chứng minh distinct calls vẫn có ModelCallLimit/ToolLimit, không vô hiệu cơ chế chặn.

## Kiểm thử và lệnh thực chạy

Đã kiểm Git/đọc [AGENTS](../../database/AGENTS.md) và code sắp sửa. Không đọc User Secrets/.env/credential thật. TestServer dùng Testing/in-memory configuration; provider/routing/geocoding/email dùng fake. Xóa opt-in DB/provider khác trong riêng process theo **tên biến từ source**, không đọc/in giá trị; chỉ bật LOG36. PostgreSQL18 riêng 127.0.0.1:55436, user log36_test, data directory `.artifacts/log36-pg` đã xác minh trước chạy.

DB mới: `log36_ai_optimized_14701f91e2`, `log36_ai_optfinal_e9aceaf440`, và bản verify **log36_ai_optverify_393f3556bc**, mỗi DB đã kiểm0 bảng public trước bootstrap. Parallel mặc định. AI bootstrap/race/partial/upgrade giữ cơ chế advisory lock và migration runner; không drop/reset DB cũ. Migration test nâng cả card/workflow từ catalog cũ và kiểm dữ liệu/receipt cũ giữ nguyên.

```powershell
git status --short
git branch --show-current
git rev-parse HEAD
# Khởi động đúng cluster test riêng đã xác minh:
& 'C:\Program Files\PostgreSQL\18\bin\pg_ctl.exe' -D 'D:\C#\Project\Logistics\.artifacts\log36-pg' -l 'D:\C#\Project\Logistics\.artifacts\log36-optimization-20261205\postgres.log' -o '-h 127.0.0.1 -p 55436' -w start
& 'C:\Program Files\PostgreSQL\18\bin\psql.exe' -h 127.0.0.1 -p 55436 -U log36_test -d postgres -At -c "SELECT current_database(),current_user,current_setting('data_directory');"
# Các lượt tạo DB dùng prefix log36_ai_optimized_/optfinal_/optverify_ +10 hex ngẫu nhiên.
$env:LOGISTICS_LOG36_DISPOSABLE = '1'
$env:LOGISTICS_LOG36_DATABASE_NAME = 'log36_ai_optverify_393f3556bc'
$env:LOGISTICS_LOG36_REVIEW_OUTPUT = 'D:/C#/Project/Logistics/.artifacts/log36-optimization-20261205'
$env:LOGISTICS_LOG36_UI_OUTPUT = 'D:/C#/Project/Logistics/.artifacts/log36-optimization-20261205/ui'
dotnet build Logistics.sln -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-optimization-bin/' -v minimal
dotnet test Logistics.sln -c Release --no-build --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-optimization-bin/' -v quiet --logger 'trx;LogFilePrefix=Verified-Regression' --results-directory .artifacts/log36-optimization-20261205
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-optimization-bin/' --filter 'FullyQualifiedName~AiAssistant' -v minimal --logger 'trx;LogFileName=Backend-Optimized-2.trx' --results-directory .artifacts/log36-optimization-20261205
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-optimization-bin/' --filter 'FullyQualifiedName~GeminiServiceReviewTests' -v minimal --logger 'trx;LogFileName=Measured-After.trx' --results-directory .artifacts/log36-optimization-20261205
dotnet test tests/Logistics.Admin.Wpf.Tests/Logistics.Admin.Wpf.Tests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-optimization-bin/' --filter 'FullyQualifiedName~GeminiWpfCallReviewTests|FullyQualifiedName~AiAssistantTests|FullyQualifiedName~AiConversationPresentationTests|FullyQualifiedName~AiProposalEditor' -v minimal --logger 'trx;LogFileName=Wpf-Verified.trx' --results-directory .artifacts/log36-optimization-20261205
node --test tests/Logistics.UnitTests/Geospatial/map-render.test.cjs tests/Logistics.UnitTests/Geospatial/map-visuals.test.cjs
git diff --check
git diff --cached --check
```

| Bằng chứng | Pass | Fail | Skip |
|---|---:|---:|---:|
| Verified-Regression: Architecture |2|0|0|
| Verified-Regression: Unit |723|0|1|
| Verified-Regression: Integration |591|0|224|
| Verified-Regression: WPF |525|0|4|
| Node map |15|0|0|

Toàn solution trong cùng lượt Verified: **1841 pass/0 fail/229 skip**. Sau lượt đó kiểm thêm riêng phần thay đổi nhỏ cuối: Missing-Information2/2 (thiếu kg là AwaitingInformation; đủ dữ kiện thiếu Map vẫn AwaitingLocation), Usage-Completeness2/2, Lookup-Clarification2/2, Wpf-Verified27/27 (thêm test không hiển thị field path kỹ thuật). Build cuối0 warning/0 error. Không coi các suite opt-in đang skip là đã kiểm chứng.

Backend giữ69 ca nền, chuyển19 mechanism probe thành regression, mở rộng service probe từ9 thành14 ca (gộp2 ca history thành1, thêm6 ca), thêm9 ca telemetry mới: hiện111 ca AI đã được phủ qua full/targeted runs. WPF17 ca nền +6 probe được cập nhật +4 ca mới =27. Không cộng lặp các lượt chạy hoặc các snapshot cộng dồn để tính số test/call tiết kiệm.

Backend-Optimized-1 có2 fail do test cũ dùng edit **payload y hệt** để đòi tăng version/vô hiệu thẻ. Đã đổi chúng sang sửa nội dung thật; Backend-Optimized-2 đạt109/109 ở thời điểm đó, các lượt toàn solution sau đều sạch. Không giữ assertion “lặp tới budget” để báo tối ưu thành công. Hình [chi tiết lượt WPF](../../.artifacts/log36-optimization-20261205/ui/optimized-turn-details-390.png) được render/kiểm bằng dữ liệu giả; các kiểm thử resize/IME/poll/input/later-response vẫn pass.

Source regression: [mechanism](../Logistics.IntegrationTests/AiAssistant/Review/GeminiMechanismReviewTests.cs), [service](../Logistics.IntegrationTests/AiAssistant/Review/GeminiServiceReviewTests.cs), [telemetry](../Logistics.IntegrationTests/AiAssistant/Review/AiOptimizationTelemetryTests.cs), [WPF](../Logistics.Admin.Wpf.Tests/Review/GeminiWpfCallReviewTests.cs), [native panel](../Logistics.Admin.Wpf.Tests/AiConversationPresentationTests.cs).

## Cách xem đúng một tin nhắn và smoke thật

Sau khi người vận hành review/áp migration mới theo runner hiện có và tự chạy API/WPF bằng cấu hình của họ:

1. Gửi “Xin chào”; mở **Chi tiết lượt xử lý** ngay dưới lượt đó, ghi TurnId, model count, HTTP count/retry và status. Không cần đọc log hoặc gửi key. Token chưa có sẽ ghi chưa có/có thể chưa đủ.
2. Gửi “Kiểm tra thông tin khách …”: phải trả thông tin, không tự soạn. Khách duy nhất không có bước chọn ép buộc; trùng tên có thể cần clarification, lựa chọn này không đổi khách draft.
3. Gửi “Soạn yêu cầu vận chuyển mới cho khách …”: khi có thẻ chọn, để yên/poll/đóng mở; số model/HTTP của lượt không tăng. Chọn một lần thì tối đa một turn tiếp tục nếu thật sự cần; xem Source/action/parent trong Details API khi cần đối soát sâu.
4. Cung cấp đủ dữ kiện nhưng chưa Map: có thẻ điểm và dừng. Chọn vị trí chỉ cập nhật thẻ/backend, không thêm turn Gemini chỉ để nhắc lại; cập nhật còn thiếu vẫn revalidate. Prepare lại không đổi phải giữ version/thẻ hiện hành.
5. Chỉ bấm Xác nhận tạo nháp sau khi xem bản hiện hành; kiểm một NORMAL/DRAFT/receipt, chưa gửi duyệt. Mất response thì đọc lại, không auto-retry ghi.
6. Nếu provider trả lỗi, giữ TurnId, các counts/status/code/RetryAfter an toàn từ Details; không gửi Authorization/key/receipt/full conversation. GET `/api/ai-assistant/conversations/{id}` với phiên Admin hiện hành trả cùng dữ liệu Details đã lọc, không cần log bí mật.

Chưa gọi Gemini thật, chưa đo quota/latency/token/cost production, chưa smoke picker WebView2 thật nối provider. Bộ nhận ý định bảo thủ cần thử thêm cách diễn đạt thực tế. Context/history serialization, catalog7 tools mỗi call và limiter nhiều instance vẫn ngoài phạm vi; ca Unicode ContextLimit còn là giới hạn đã biết. Telemetry mới không khôi phục được HTTP attempts đã thiếu trong lịch sử: **vẫn chưa quy chắc dashboard23→26 cho tin nhắn cũ**. Dashboard project có thể khác số SendAsync đã bắt đầu vì caller khác hoặc attempt không tới provider.

Cluster test đã được dừng sau kiểm thử, giữ dữ liệu/bằng chứng. Không áp migration vào DB ứng dụng hoặc sửa cấu hình bí mật. Diff để review.
