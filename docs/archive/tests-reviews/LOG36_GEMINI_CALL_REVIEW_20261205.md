# LOG-36 — điều tra số request Gemini và giới hạn lượt xử lý

Đây là baseline lịch sử trước tối ưu. Source probe đã được chuyển thành regression kiểm hành vi đã sửa; xem [kết quả triển khai tiếp nối](LOG36_OPTIMIZATION_20261205.md). JSON/TRX baseline trong thư mục bằng chứng cũ được giữ nguyên.

Ngày 05/12/2026, UTC+7. Branch `feature/LOG-36-admin-ai-assistant`, HEAD `12e5bb4e133a05b998695d63219f57a5da13d754`.

## Kết luận và mức độ chứng minh

**Chưa thể quy cả mức tăng dashboard 23 → 26 và lỗi 503 1 → 2 cho tin nhắn thực tế được nêu.** Không truy cập dashboard, prompt, credential hoặc DB vận hành. Số liệu project có thể chứa các caller khác và cửa sổ tổng hợp khác nhau. Telemetry hiện tại không có HTTP-attempt correlation để đối chiếu một-một.

Đã chứng minh bằng source và tái hiện cô lập:

- Một tin nhắn có thể cần nhiều vòng model/tool. Ca fake HTTP `09a` có **1 thao tác / 1 turn / 2 GenerateAsync / 3 HTTP attempt**, trạng thái **503, 200, 200**, với một tool MCP. Kết quả cuối vẫn thành công. Đây là một cơ chế tương thích với quan sát, không phải chứng minh nguyên nhân lượt vận hành.
- Lời chào và yêu cầu soạn mới chưa có dữ kiện **không bắt buộc** gọi nhiều lần: ca service thật `01-service`/`02-service`, khi provider giả trả lời trực tiếp, đều **1 turn / 1 model call / 1 HTTP 200 / 0 tool**.
- Chọn khách và xác nhận vị trí có **turn tiếp tục tự động ở backend**. WPF chỉ POST action, không tự POST thêm message. Replay action cùng key không chạy lại model.
- `search_customers` chưa phân biệt ý định tra cứu và soạn nháp: ở hội thoại tạo mới, có kết quả và chưa có proposal Created thì vẫn phát CustomerChoice. Thao tác chọn thẻ của ca tra cứu thuần túy vẫn tạo lượt “Hãy tiếp tục…”. Backend không tự tạo nháp chỉ vì search; việc model chuyển sang prepare phụ thuộc phản hồi model.
- Orchestrator không có trạng thái dừng “đang chờ Admin” hoặc phát hiện tool lặp không tiến triển. `CustomerSelectionRequired`, dữ kiện thiếu, và prepare payload không đổi có thể lặp đến giới hạn. Trong ca sau chọn khách, lựa chọn đã được lưu đúng nhưng continuation lặp prepare 6 lần và dừng **ModelCallLimit**.
- Không tìm thấy polling kích hoạt Gemini, retry HTTP ghi chồng ở WPF, hoặc một lần bấm bị nhân đôi bởi event handler trong các đường đã kiểm. Có busy guard, idempotency và đăng ký/hủy event theo vòng đời panel. Probe WPF và service xác nhận các đường này với fake transport.
- Bốn giới hạn khác nhau đang bị gom vào cùng thông báo WPF. **Không được suy ra “hết quota”** từ thông báo “Lượt này đã tới giới hạn xử lý”.

Fake provider xác minh cơ chế khi nhận chuỗi function call đã kịch bản hóa. Nó không chứng minh Gemini thật đã chọn cùng chuỗi tool, không đánh giá năng lực model hoặc quota thực tế.

## Phạm vi source đã đối chiếu

Chỉ đọc AGENTS áp dụng và code liên quan; không rà toàn bộ tài liệu. [database/AGENTS.md](../../database/AGENTS.md) không dẫn tới thay migration trong đợt này.

| Đường | Source chính |
|---|---|
| WPF gửi, retry, polling, action | [AiAssistantViewModel](../../src/Frontend/Logistics.Admin.Wpf/ViewModels/AiAssistantViewModel.cs), [panel event](../../src/Frontend/Logistics.Admin.Wpf/Views/AiAssistant/AiAssistantPanel.xaml.cs), [API client](../../src/Frontend/Logistics.Admin.Wpf/Services/AiAssistantApiClient.cs), [auth handler](../../src/Frontend/Logistics.Admin.Wpf/Services/AuthenticatedHttpHandler.cs) |
| HTTP → owner/lease/turn/context | [controller](../../src/Backend/Logistics.Api/Controllers/AiAssistantController.cs), [service](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.cs), [cards](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Cards.cs) |
| Vòng model/tool và giới hạn | [orchestrator](../../src/Backend/Logistics.Application/AiAssistant/AiChatOrchestrator.cs), [options/invocation contracts](../../src/Backend/Logistics.Application/AiAssistant/AiAssistantServices.cs) |
| MCP và nghiệp vụ | [factory/SDK transport](../../src/Backend/Logistics.Infrastructure/AiAssistant/Mcp/LogisticsMcpSessionFactory.cs), [catalog/schema](../../src/Backend/Logistics.Infrastructure/AiAssistant/Mcp/AiToolCatalog.cs), [tool handlers](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Tools.cs), [plan handler](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Plans.cs), [confirmation](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Confirmation.cs) |
| HTTP Gemini và lỗi UI | [adapter](../../src/Backend/Logistics.Infrastructure/AiAssistant/Gemini/GeminiModel.cs), [registration](../../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantRegistration.cs), [error presentation](../../src/Frontend/Logistics.Admin.Wpf/Services/AiErrorPresentation.cs) |
| Metadata lưu | [entities](../../src/Backend/Logistics.Domain/Entities/AiConversation.cs), [EF mapping](../../src/Backend/Logistics.Infrastructure/Persistence/Configurations/AiAssistantConfiguration.cs) |

Snapshot SHA-256 của toàn bộ file Git hiện có trước review ở [baseline-hashes.json](../../.artifacts/log36-gemini-review-20261205/baseline-hashes.json). Bản kiểm cuối xác nhận các file đó không bị thay đổi. Chỉ thêm probe/test và báo cáo review; không sửa source sản phẩm, schema, model, options hoặc giới hạn. Các thay đổi LOG-36 có sẵn trước review được bảo toàn.

## Luồng thực tế và đơn vị đếm

| Thao tác Admin | Endpoint/đường vào | Turn | Model/tool/HTTP |
|---|---|---|---|
| Gửi một tin | POST `/api/ai-assistant/conversations/{id}/messages` | Một turn mới với ClientMessageId, nếu chưa tồn tại | ContextAsync → mở MCP/list 7 tools → vòng GenerateAsync → nếu function call thì MCP call → thêm model content/tool response → GenerateAsync tiếp; text công khai thì kết thúc |
| Chọn khách | POST `.../cards/{cardId}/actions`, SelectCustomer | Action lưu lựa chọn trước; backend gọi ChatAsync với ClientMessageId = CommandKey | Tạo một turn tiếp tục. Ít nhất một model call khi provider được bật, nếu không bị chặn trước generation. Không phải POST message thứ hai từ WPF |
| Xác nhận một vị trí | Cùng endpoint, ConfirmLocation, sau receipt của picker | Lưu đúng điểm, tăng proposal version/vô hiệu kết quả cũ, rồi cùng cơ chế continuation | Có thể có một turn/model loop cho mỗi điểm được xác nhận; chưa đo chuỗi picker thật nối provider, chỉ source và test picker giả có sẵn |
| Để sau/tiếp tục thẻ nháp; sửa bằng form | action Defer/Resume; PUT proposal | Không tạo turn model | API cập nhật trạng thái/đề xuất, Get trả snapshot; không GenerateAsync |
| Xác nhận tạo NORMAL/DRAFT | POST `.../confirm` | Không gọi Gemini | MCP xác nhận riêng + transaction writer/receipt/audit, có idempotency; giữ cơ chế hiện có |
| Poll mỗi giây/tải lại/mở history | GET conversation, list, capability | Không tạo turn | Chỉ đọc DB/quyền/dữ liệu ngữ cảnh. Có thể nhiều GET WPF nhưng **0 Gemini** từ các GET này |
| Thử lại khi mất response | WPF GET đối soát trước | Completed/Processing: không gửi lại; chưa có turn: cùng message ID; đã Failed/Interrupted và Admin chọn retry: ID mới | Cùng ID được backend trả kết quả cũ; retry rõ ràng bằng ID mới là một turn mới, không phải retry adapter |

MCP initialize/list/call chạy JSON-RPC trên pipe stream nội bộ; không dùng Gemini transport. Một reply model có thể chứa nhiều functionCall: chúng chạy tuần tự trong cùng vòng, không phải mỗi tool tự gọi Gemini. Nếu reply có cả text và functionCall, nhánh functionCall được xử lý; text đó chưa phải câu trả lời cuối.

Service lấy capacity slot trước kiểm duplicate; conversation row lock, ClientMessageId unique, version và lease bảo vệ lượt. Duplicate trả Get trước RequireIdle/version check nên replay ID cũ có thể đọc turn đang xử lý hoặc đã hoàn tất. Capacity đầy vẫn có thể trả conflict trước bước dedup; điều này không tạo thêm model call.

WPF chặn khi IsBusy/IsProcessing, tắt HTTP replay cho mọi non-GET. Auth handler có thể refresh token và replay GET sau 401, nhưng không replay POST/PUT AI. Panel có cờ `attached` và hủy subscription. Hai đường Enter/click đều đi SendAsync với guard; test native Enter/IME có sẵn vẫn pass. Probe mới không thay thế kiểm thử mọi cấu hình bàn phím/hardware ngoài thực tế.

## Retry, giới hạn và lỗi chính xác

Các con số dưới là **default trong source/probe**; không đọc cấu hình runtime vận hành. Không thay hoặc tăng chúng.

| Điều kiện | Cơ chế và bằng chứng |
|---|---|
| HTTP 429/502/503 | Adapter tối đa **2 attempt/GenerateAsync**: lần đầu lỗi thì retry một lần; lần hai không retry. RetryAfter Delta ưu tiên, rồi Date, rồi mặc định 1 giây; âm quy về 0. Probe 429 chờ 1 giây đo khoảng 1.023 giây toàn ca |
| RetryAfter >10 giây | Dừng ngay, không chờ và không đọc body lỗi. Hiện trả **ProviderQuota kể cả khi status là 503/502**; ca `09i` chứng minh lỗi phân loại. Không phải bằng chứng quota đã cạn |
| 429 cuối cùng | ProviderQuota; không lưu RetryAfter vào turn/DTO, UI chỉ nói thử lại sau |
| HTTP 500 và lỗi network | 500 không retry; network exception không được adapter retry. Service catch chung thành AssistantUnavailable; không có retry Polly/resilience thứ hai trong đăng ký AI được kiểm |
| 503 liên tục | 1 logical call, 2 attempt, ProviderUnavailable. **0 invocation Model lưu**, vì GenerateAsync chưa trả thành công |
| ModelCallLimit | Tối đa 6 vòng model. Ca 1 tool/vòng: 6 model + 6 tool; vòng cuối vẫn thực thi tool rồi hết vòng lặp và throw, không còn cơ hội nhận text cuối. Proposal/cards có thể đã được lưu dù turn Failed |
| ToolLimit | Tối đa 12 tool trong turn. Đếm tăng trước thực thi. Ca 3 tool/reply: 5 model, 12 tool thực thi; tool thứ 13 bị từ chối trước handler, không có invocation của tool đó |
| ContextLimit | `contents.ToJsonString().Length > 60000`, kiểm trước mỗi GenerateAsync. Đây là ký tự JSON, không phải TPM hoặc token window của provider; không tính system instruction và schemas |
| ToolOutputLimit | Output tool >24000 ký tự được thay bằng error/guidance nhỏ. Không phải exception kết thúc turn; nếu model tiếp tục lặp có thể hết ModelCallLimit. Metadata Tool khi đó Failed, dù handler gốc đã trả Completed |
| ProviderOutputLimit | Response stream vượt **256000 byte**, dừng trước parse reply/usage. Tách biệt maxOutputTokens=4096. Ca fake 256001 byte có 1 attempt, không retry |
| Provider finishReason khác STOP | IncompleteModelOutput; ca MAX_TOKENS không trở thành ProviderOutputLimit hoặc ProviderQuota. UI hiện rơi về AssistantUnavailable và cho retry |
| Turn/network timeout | Turn default120 giây, lease135 giây, HttpClient Gemini45 giây, WPF150 giây. Cancellation trước timeout nội bộ thành Cancelled; timer thành Timeout; không có hàng đợi RPM/TPM. Thời hạn không được cộng lại thành quota |

Nếu mọi model call thành công sau một retry, default6 vòng cho phép tối đa12 HTTP attempt trong một turn. Nhiều tool trong cùng reply không nhân trực tiếp con số này. Một GenerateAsync hiện không tự tạo 3 HTTP attempt; nếu xác định chắc chắn chỉ một logical call mà dashboard tăng3, cần xem các caller/turn khác hoặc cách tổng hợp của dashboard.

AiTurnCapacity chỉ giới hạn4 turn đồng thời trong một process. Nó không điều tiết RPM/TPM/RPD theo project/model, không phối hợp nhiều API instance và không đếm retry như một đơn vị rate riêng.

## Kết quả tái hiện

Test dùng GeminiModel adapter thật với HttpMessageHandler cục bộ, AiChatOrchestrator thật và MCP SDK/pipe thật. Các ca service dùng AiAssistantService/PostgreSQL test thật. Hai ca `07a/b` cố ý stub semantic result của handler qua MCP thật; `07c/d` dùng handler nghiệp vụ thật. Không có kết nối Gemini, geocode/routing công khai hoặc email.

M = số GenerateAsync đã bắt đầu, H = HTTP attempt đã vào fake handler, T = tool đã thực thi, A = thao tác gửi/chọn/retry có tính cả replay chủ động. Các snapshot nối tiếp cùng probe là **số cộng dồn**, không cộng chúng với nhau. Thời gian là wall-clock probe gồm DB/MCP/scheduling và RetryAfter giả, không phản ánh độ trễ Gemini thực tế. Usage cố định do fake provider trả **123 input/17 output mỗi reply thành công**, không phải token thực/cost hoặc ước tính của ứng dụng.

| Ca/bằng chứng JSON | A / turn | M / H / T | Kết quả, thứ tự chính | ms |
|---|---:|---:|---|---:|
| [01-service-greeting](../../.artifacts/log36-gemini-review-20261205/01-service-greeting.json) | 1/1 | 1/1/0 | Xin chào → text, Completed | 1951 |
| [02-service-empty-request](../../.artifacts/log36-gemini-review-20261205/02-service-empty-request.json) | 1/1 | 1/1/0 | Soạn mới → hỏi thiếu dữ kiện, Completed | 1544 |
| [03-lookup-only-card](../../.artifacts/log36-gemini-review-20261205/03-lookup-only-card.json) | 1/1 | 2/2/1 | search → model text; vẫn có CustomerChoice dù tin chỉ tra cứu, không proposal | 1664 |
| [04b-draft-intent-choice](../../.artifacts/log36-gemini-review-20261205/04b-draft-intent-choice.json) | 2/2 | 3/3/1 | Tìm để soạn:2 M, chọn: thêm1 M/1 turn | 5288 |
| [04-choice-continuation-replay](../../.artifacts/log36-gemini-review-20261205/04-choice-continuation-replay.json) | 3/2 | 3/3/1 | Tra cứu thuần → chọn → replay key: không thêm model/turn | 3107 |
| [05a-selected-context-reused](../../.artifacts/log36-gemini-review-20261205/05a-selected-context-reused.json) | 4/3 | 4/4/1 | Sau bước trước nhắn tiếp: selectedCustomer đúng trong context; thêm1 M, 0 search | 4027 |
| [05b-search-again-is-allowed](../../.artifacts/log36-gemini-review-20261205/05b-search-again-is-allowed.json) | 5/4 | 6/6/2 | Model cố ý search lại cùng query: thêm2 M, 1 search và thẻ Pending mới; không có guard ngăn chọn lại | 5462 |
| [06a-map-cards-then-model](../../.artifacts/log36-gemini-review-20261205/06a-map-cards-then-model.json) | 1/1 | 2/2/1 | prepare có khách/điểm/lô và cả giờ lấy/giao, chưa receipt → 2 thẻ điểm + draft; vẫn gọi model thêm1 lần | 4219 |
| [06b-unchanged-prepare-loop](../../.artifacts/log36-gemini-review-20261205/06b-unchanged-prepare-loop.json) | 2/2 | 8/8/7 | Turn sau thêm6 prepare giống nhau; version1→7, nhiều thẻ cũ vô hiệu, ModelCallLimit; không ghi request | 8874 |
| [07a](../../.artifacts/log36-gemini-review-20261205/07a-wait-for-admin.json)/[07b](../../.artifacts/log36-gemini-review-20261205/07b-missing-coordinates.json) | mỗi1/1 | mỗi6/6/6 | Stub CustomerSelectionRequired/LocationConfirmationRequired trả cùng error6 lần → ModelCallLimit | 22/25 |
| [07c-actual-customer-selection-required](../../.artifacts/log36-gemini-review-20261205/07c-actual-customer-selection-required.json) | 1/1 | 6/6/6 | search1, prepare5 đều CustomerSelectionRequired → ModelCallLimit, chưa có proposal | 3360 |
| [07d-after-selection-limit](../../.artifacts/log36-gemini-review-20261205/07d-after-selection-limit.json) | 2/2 | 12/12/12 | Chọn thành công, turn tiếp tục thêm6 prepare không đổi; proposal v6, ModelCallLimit | 8873 |
| [08a-repeat-one-tool](../../.artifacts/log36-gemini-review-20261205/08a-repeat-one-tool.json) | 1/1 | 6/6/6 | get_request_context cùng args/error NoRequestContext6 lần → ModelCallLimit | 22 |
| [08b-repeat-three-tools](../../.artifacts/log36-gemini-review-20261205/08b-repeat-three-tools.json) | 1/1 | 5/5/12 | 3 cùng tool/reply; attempt tool13 bị chặn → ToolLimit | 20 |
| [09a-503-then-tool-success](../../.artifacts/log36-gemini-review-20261205/09a-503-then-tool-success.json) | 1/1 | 2/3/1 | 503→200 function search→200 text, Completed | 14 |
| [09b](../../.artifacts/log36-gemini-review-20261205/09b-continuous-503.json)/[09h lưu DB](../../.artifacts/log36-gemini-review-20261205/09h-persisted-failed-attempt-gap.json) | mỗi1/1 | mỗi1/2/0 | 503,503 → ProviderUnavailable; không có record Model | 12/1588 |
| [09c-429-retry](../../.artifacts/log36-gemini-review-20261205/09c-429-retry.json) | 1/1 | 2/3/1 | 429 chờ1s →200 search→200 text | 1023 |
| [09d](../../.artifacts/log36-gemini-review-20261205/09d-429-long-wait.json)/[09i](../../.artifacts/log36-gemini-review-20261205/09i-503-long-wait.json) | mỗi1/1 | mỗi1/1/0 | RetryAfter11s của429 hoặc503 đều trả ProviderQuota ngay | 8/6 |
| [09e](../../.artifacts/log36-gemini-review-20261205/09e-500-no-retry.json)/[09f](../../.artifacts/log36-gemini-review-20261205/09f-502-retry.json)/[09g](../../.artifacts/log36-gemini-review-20261205/09g-network-no-retry.json)/[09j](../../.artifacts/log36-gemini-review-20261205/09j-continuous-429.json) | mỗi1/1 | xem bảng đầy đủ | 500 không retry;502 retry;network không retry;429 liên tục2 attempt rồi ProviderQuota | 8/10/20/16 |
| [10a-replay-poll-lost-response](../../.artifacts/log36-gemini-review-20261205/10a-replay-poll-lost-response.json) | 3/1 | 1/1/0 | Gửi, duplicate khi đang chạy, bỏ response rồi replay cùng ID; thêm10 GET: không tăng M | 4717 |
| [10b-explicit-retry-new-turn](../../.artifacts/log36-gemini-review-20261205/10b-explicit-retry-new-turn.json) | 3/2 | 2/3/0 | Failed 503×2; replay cùng ID không gọi; retry rõ ràng ID mới →200 | 3085 |
| [11a-initial-context](../../.artifacts/log36-gemini-review-20261205/11a-initial-context.json) | 1/1 | 0/0/0 | contents vượt60k ngay đầu → ContextLimit | 6 |
| [11b-output-expands-context](../../.artifacts/log36-gemini-review-20261205/11b-output-expands-context.json) | 1/1 | 3/3/3 | Tool data23k lặp3 lần → ContextLimit trước lần model4 | 607 |
| [11c-oversize-tool-output](../../.artifacts/log36-gemini-review-20261205/11c-oversize-tool-output.json) | 1/1 | 6/6/6 | Tool data25k bị thay ToolOutputLimit; vòng vẫn chạy → ModelCallLimit | 44 |
| [11d](../../.artifacts/log36-gemini-review-20261205/11d-provider-byte-cap.json)/[11e](../../.artifacts/log36-gemini-review-20261205/11e-provider-max-tokens.json) | mỗi1/1 | mỗi1/1/0 | 256001 byte→ProviderOutputLimit; MAX_TOKENS→IncompleteModelOutput | 27/5 |
| [11f-history-schema-budget](../../.artifacts/log36-gemini-review-20261205/11f-history-schema-budget.json) | 1/16* | 1/1/0 | 15 turn seed; gửi7 history pairs, Completed | 1518 |
| [11g-unicode-history-context](../../.artifacts/log36-gemini-review-20261205/11g-unicode-history-context.json) | 1/16* | 0/0/0 | Cùng raw length nhưng history có Unicode escape → ContextLimit trước HTTP | 2514 |

`*` 15 turn được seed để kiểm budget, không phải 15 thao tác Admin đã gọi provider trong probe. `07a/b` không tuyên bố production preview trả đúng tên error stub đó.

[Bảng toàn bộ ca và thời lượng](../../.artifacts/log36-gemini-review-20261205/case-summary.md), [CSV thứ tự tool/status/usage giả](../../.artifacts/log36-gemini-review-20261205/case-summary.csv) và JSON từng ca nằm tại [thư mục bằng chứng](../../.artifacts/log36-gemini-review-20261205/). JSON ghi tool outcome metadata; service không lưu argument hash/output nên các ô `not-persisted`/0 là **không có số đo từ metadata**, không phải argument rỗng/output0. Probe MCP độc lập ghi hash và kích thước từ handler trực tiếp.

WPF mới: [10c](../../.artifacts/log36-gemini-review-20261205/10c-wpf-busy-poll-card.json) kiểm gửi hai lần khi busy chỉ1 POST message, polling/reload chỉ GET, chọn thẻ chỉ1 POST action; [10d](../../.artifacts/log36-gemini-review-20261205/10d-wpf-lost-response-retry.json) kiểm server Completed nhưng client mất response, nút retry đọc lại và không POST tiếp. Bốn theory `ui-*.json` xác nhận cùng Code=Limit/message và Retry=false. Đây là fake API test của VM, không đếm model giả ở phía WPF.

## Context, usage và khả năng truy vết hiện có

ContextAsync gửi currentRequest hoặc proposal hiện hành, selectedCustomer, tối đa3 phương án, sau đó history tối đa12 Completed turns đã lọc budget và tin mới. Không gửi lại lịch sử function call từ turn cũ; trong một turn thì mỗi vòng gửi lại toàn bộ contents đang tăng, gồm mọi functionCall/functionResponse trước đó. History Failed không được đưa vào history Completed; dữ liệu lựa chọn/đề xuất vẫn lấy trạng thái hiện hành.

Lựa chọn khách đã được đưa đúng vào context. Prompt cũng nhắc giữ lựa chọn. Nhưng mọi turn vẫn list đủ7 tools; search lại cùng query vẫn được phép và tạo thẻ chọn mới. Thiếu ở đây là điều kiện sử dụng/tiến triển, không phải đã chứng minh backend làm mất selectedCustomer.

Trong ca service `02`, request JSON thực qua fake handler có contents386 ký tự JSON, system5685, tools5972, toàn body12148 byte. **Chỉ contents** chịu MaxContextChars. Hai schema payload validate/prepare chiếm1448+1630=3078 ký tự trong tool definitions, được gửi lại ở mỗi attempt; các con số là kích thước JSON serialize có escape, không phải token.

Ca history ASCII `11f`: contents55486 ký tự/byte, system5685, tools5972, body67248 byte; gửi7 pairs từ15 turn. Budget history dùng độ dài text/raw JSON còn guard dùng ToJsonString, vì vậy không cùng đơn vị. Ca Unicode cùng raw length bị ContextLimit trước call đầu (`11g`). Không cần tăng quota/model để giải thích ca này.

Ca prepare không đổi `06b`: contents lần lượt2557→5833→9109→12385→15661→18937 trong turn sau; mỗi response prepare khoảng2009 ký tự, lặp cùng payload nhưng version tăng. Full payload đã có trong args và xuất hiện lại trong tool result; full proposal còn có trong context đầu turn. Đây là nơi có thể thu gọn mà không bỏ validator/tính thời gian backend. Với request đã lưu, ContextAsync đã đọc snapshot, `get_request_context` vẫn có thể gửi lại cùng dữ liệu; chưa đo một ca request đã lưu lớn trong review này.

| Metadata hiện tại | Đo được / chưa đo được |
|---|---|
| AiTurn ID, ClientMessageId, sequence, status, ErrorCode, CreatedAt | Có turn correlation và lỗi cuối. Chưa có source-action/parent-action correlation chuyên dụng; continuation dùng CommandKey làm message ID |
| Invocation Model Completed, duration, input/output token | **Chỉ sau GenerateAsync thành công**; duration gộp cả retry/wait. Không có logical-call ID, ordinal hay HTTP attempt/status/retry count |
| Invocation Tool name/outcome/duration | Có thứ tự trong JSON array; outcome chỉ Failed/Completed. Không lưu tool error code, canonical argument hash, output size hoặc no-progress reason |
| Usage | Adapter lấy trực tiếp `usageMetadata.promptTokenCount` và `candidatesTokenCount`; thiếu thì null, không tự ước tính. Không lưu total/cache/thought token hoặc usage của response bị loại bởi finishReason/byte cap |
| GenerateAsync thất bại / process chết | Không có record Model của lần thất bại; turn bình thường có record Turn với mã lỗi, duration0. Invocation thu trong bộ nhớ đến cuối turn; crash trước finish có thể mất cả các record đã chạy. ErrorCode cuối không cho biết chính xác attempt count |
| GET response WPF | Có status/error/action, không trả invocations/usage. UI không thể dựng lại request Gemini từ số GET hoặc progress text |

Do đó không dùng `count(Kind=Model)` làm tổng số request Gemini. Probe `09h` lưu turn lỗi nhưng metadata Model=0 trong khi handler nhận2 attempt; probe `09a` có2 Model Completed nhưng3 attempt.

## Kế hoạch tối ưu đề xuất — chưa triển khai

Ưu tiên giữ model, MCP, xác nhận Admin, quyền owner, validation, shared calculator, version/fingerprint, transaction và idempotency. Không ép mọi tin thành một model call.

### P0 — làm rõ số đo và lỗi trước khi đánh giá hiệu quả

**Vấn đề chứng minh:** thiếu attempt telemetry, usage thất bại, bốn limit chung thông báo, 503 RetryAfter dài bị gọi ProviderQuota. Vị trí: adapter, invocation contract/storage, service finish và WPF error presentation.

Thêm correlation `turnId → logicalCallId/ordinal → attemptId/ordinal`, action kind/parent ID, model, status/exception category, duration và retry delay; đếm attempt trước SendAsync, ghi kết quả trong finally kể cả lỗi/hủy. Ghi tool name, mã lỗi, kích thước input/output, fingerprint nội bộ để phát hiện lặp và reason dừng. Chỉ ghi usage khi provider có trả, đánh dấu nguồn; tuyệt đối không log key/header/bearer/receipt/full prompt/payload khách. Hash dữ liệu dùng khóa nội bộ khi có nguy cơ suy ngược dữ kiện, không log nguyên arguments. Tách ProviderUnavailable, ProviderRateLimited/RetryDeferred và bốn limit; giữ ErrorCode gốc trong DTO/UI, thêm retryAt/retryAfter nếu có.

**Giảm call kỳ vọng:** 0 trực tiếp; mục tiêu là đo đúng trước/sau. **Rủi ro:** log PII, telemetry mất khi hủy hoặc làm chậm transaction. **Nghiệm thu:** `09a` phải liên kết2 logical/3 attempt; `09h`1 logical thất bại/2 attempt; cả cancel/output cap cũng có record kết thúc; UI hiển thị đúng từng mã, 503 không đổi thành quota chỉ vì wait dài; kiểm tra log không chứa dữ liệu cấm.

### P1 — đúng ý định hội thoại và điểm dừng cần Admin

**Vấn đề chứng minh:** search thuần cũng phát lựa chọn; thẻ chờ không dừng model loop; lựa chọn đã lưu vẫn có continuation chung “tiếp tục”. Vị trí: tool contract/schema, ToolAsync search/prepare, card action, orchestrator và ContextAsync/system instruction.

Tách tra cứu khỏi lựa chọn cho một workflow soạn nháp rõ ràng. Ý định tra cứu không tự bật soạn nháp, không phát thẻ chọn bắt buộc; xem thông tin chỉ trong phạm vi dữ kiện được phép hiện có. Kết quả tool có loại trạng thái backend như `NeedsAdminSelection`, `NeedsLocationConfirmation`, `ReadyForConfirmation`, `NeedsMoreData`, có card/source identity; không để model tự cấp quyền ghi hoặc tự chỉ định actor/endpoint.

Khi backend đã phát thẻ cần thao tác, hoàn tất lượt bằng trạng thái chờ đã lưu và trả card, giải phóng lease; chỉ tiếp tục khi Admin thực hiện đúng hành động. Không tiếp tục duyệt hết batch nếu một tool đã chuyển sang chờ khiến các tool còn lại không còn hợp lệ. Với lỗi thiếu thông tin chưa có card, có thể cho model một lần diễn đạt câu hỏi; phải có điểm dừng rõ. Việc resume dùng lựa chọn/dữ kiện hiện hành và mục tiêu của workflow, không tự chuyển từ tra cứu sang tạo yêu cầu.

**Giảm theo ca đo:** trước lựa chọn `04b`2→1 logical call; gồm chọn xong3→2 nếu continuation vẫn cần1 call. `06a`2→1 ở mốc chờ Map. `07c/d` mỗi turn lặp6 có thể dừng ở call phát trạng thái chờ, tối đa bớt5 call/turn trong script này. Tra cứu thuần ở `03` có thể vẫn cần2 call để model giải thích tool result; không hứa giảm xuống1. Tránh thao tác chọn thừa của `04` bỏ được continuation1 call đã đo, nhưng không phải thống kê tiết kiệm production.

**Rủi ro:** mất câu hỏi tự nhiên hoặc mất dòng tool cần thiết khi dừng batch; thẻ stale/resume trùng. **Nghiệm thu:** tra cứu không có proposal/choice ép buộc; chờ thẻ không gọi model tiếp; đóng/mở giữ trạng thái chờ, lease đã giải phóng; chọn đúng một lần resume, replay không thêm turn; map từng điểm và thay đổi proposal vẫn vô hiệu đúng bản; giữ test xác nhận/rollback/owner.

### P1 — dùng lại dữ kiện và chặn lặp không tiến triển

**Vấn đề chứng minh:** selectedCustomer đã đúng nhưng search lại vẫn phát thẻ; prepare cùng payload tăng version và vô hiệu cards6 lần. Vị trí: ContextAsync, search/prepare handlers, ApplyProposal và orchestrator.

Không tìm/chọn lại khách đã được Admin chọn nếu không có yêu cầu đổi hoặc căn cứ nguồn thay đổi. Muốn đổi phải có ý định rõ và lại xác nhận đúng card. Giữ trường selectedCustomer hiện hành, bổ sung trạng thái đã chọn/đang chờ cho tool routing.

Dùng khóa tiến triển theo tool + canonical arguments + semantic source fingerprint + trạng thái chờ. **Không lấy riêng proposal version làm tiến triển**, vì prepare hiện tự tăng version dù payload y hệt. Chặn lặp giống nhau trước khi gọi handler lại, kể cả các phần tử trùng trong một reply. Prepare không đổi phải không tăng version/phát lại card nếu validation/receipt/source không đổi; vẫn recheck eligibility khi cần. Có đường thoát ngắn rõ ràng thay vì dùng hết budget.

**Giảm theo ca đo:** nhắn sau chọn với đủ context đã đạt1 call/0 search (`05a`); loại lượt tìm lại không cần thiết `05b` có thể bỏ1 tool và1 trong2 model call của turn đó. Guard dừng ở model response thứ2 với cùng tool có thể giới hạn ca `08a` ở2 model thay6, giảm4; cụ thể còn phụ thuộc cơ chế kết thúc bằng card/câu hỏi. Không cộng số giảm của guard và “chờ Admin” như hai lợi ích độc lập trên cùng turn.

**Rủi ro:** cache sai khách đã đổi eligibility, bỏ qua preview hợp lệ cùng args nhưng nguồn mới, cản pagination hoặc chỉnh sửa thật. **Nghiệm thu:** cùng args/nguồn không gọi tool lại hoặc tăng version; đổi query/page/payload/source hợp lệ vẫn chạy; giả mạo quyền/receipt vẫn chặn; cần xác nhận mới khi dữ liệu thật đổi. Test cả3 calls trùng cùng batch và vòng sau.

### P2 — thống nhất budget, thu gọn context/tool output

**Vấn đề chứng minh:** history raw-length khác JSON-length, Unicode có thể bị ContextLimit ngay đầu; system/schema gần11.7k ký tự ngoài guard; output lặp làm contents tăng tuyến tính và phải gửi lại toàn bộ mỗi vòng.

Tính budget nhất quán trên biểu diễn serialize thực, trừ system/tools và reserve tool response; giữ hạn mức hiện có. Thu gọn prepare output thành ref/version/fingerprint, các issue/trạng thái thay đổi và dữ kiện model cần trả lời; không lặp full payload đã có nếu không đổi. Khi tải lại hoặc dữ liệu mới phải vẫn cung cấp snapshot đủ cho nghiệp vụ. Xem xét catalog theo ngữ cảnh/quy trình bằng backend allowlist, giữ MCP/schema validation và quyền hiện có; chỉ thay sau khi có phép đo usage đầy đủ. Không bỏ số tính backend hoặc dữ kiện khách gốc trong so sánh.

**Giảm theo ca đo:** có cơ sở giảm byte/ký tự lặp (response prepare khoảng2009 ký tự/lần ở `06b`, schema payload đôi3078 ký tự); **chưa đủ cơ sở hứa giảm token hoặc số model call**. Sửa budget có thể tránh local ContextLimit ở Unicode nhưng phải cắt history có kiểm chứng, không tăng giới hạn. **Rủi ro:** mất dữ kiện/nhầm source, model phải hỏi lại, tool không được list đúng bước. **Nghiệm thu:** ASCII/Unicode đều budget đúng; dữ kiện mới/owner/sourceVersion đúng; các ca request đã lưu lớn và proposal30 điểm/100 lô vẫn giải thích thiếu căn cứ; đo byte và provider usage thật khi được phép sau này.

### P2 — điều tiết backend theo project/model, tính cả retry

**Vấn đề chứng minh:** chỉ có semaphore turn/process, 429/503 retry vào cùng đường generation, không có quota-aware admission và UI không nhận thời gian chờ. Chưa đo tải production hoặc biết giới hạn project thực.

Đặt admission trước mỗi HTTP attempt, kể cả retry, dùng bucket theo project/model không lộ key; phối hợp nhiều instance nếu triển khai nhiều instance. Queue có giới hạn và cancellation, jitter/backoff theo RetryAfter trong ngân sách thời gian hiện có; không giữ lease hết hạn trong queue dài hoặc retry thao tác nghiệp vụ. Tham số RPM/TPM phải do vận hành xác nhận, không suy từ model name hoặc tăng limits hiện tại. UI phân biệt bận nội bộ, provider tạm lỗi và rate limit, hiện thời điểm có thể thử lại.

**Giảm call kỳ vọng:** không hứa giảm call thành công; chỉ có khả năng giảm attempt thất bại khi burst và cần đo sau. **Rủi ro:** queue làm timeout/lease expire, starvation, limiter không đồng bộ instance. **Nghiệm thu:** fake clock/load xác nhận mọi retry cần token, giới hạn queue, hủy không send muộn, RetryAfter đúng, công bằng giữa conversation và không ảnh hưởng transaction xác nhận.

Trình tự triển khai đề xuất: P0 telemetry/lỗi → P1 ý định/chờ thẻ → P1 no-progress/reuse → P2 context → P2 admission dựa số đo. Mỗi bước giữ probe trước/sau, không thay model, không tăng max calls, không bỏ MCP hay giảm validation.

## Dữ liệu tối thiểu để đối chiếu lượt thực tế

Không cần gửi key, User Secrets, .env, connection string hoặc prompt/khách hàng. Người vận hành có quyền có thể chọn đúng turn theo thời điểm/ClientMessageId ở môi trường của họ, rồi xuất **chỉ** ID tương quan (có thể thay bằng nhãn), sequence, CreatedAt + timezone, status, ErrorCode và từng invocation kind/name/outcome/duration/usage. Không xuất UserText, Answer, payload, card payload hoặc receipt. Query chỉ đọc sau đây là mẫu để người vận hành tự chạy; review này không chạy vào DB ứng dụng:

```sql
SELECT t.id, t.conversation_id, t.client_message_id, t.sequence,
       t.created_at, t.status, t.error_code, i.ordinality AS invocation_order,
       i.value->>'kind' AS kind, i.value->>'name' AS name,
       i.value->>'outcome' AS outcome, i.value->>'durationMs' AS duration_ms,
       i.value->>'inputTokens' AS input_tokens,
       i.value->>'outputTokens' AS output_tokens
FROM public.ai_turns t
LEFT JOIN LATERAL jsonb_array_elements(t.invocations)
     WITH ORDINALITY AS i(value, ordinality) ON true
WHERE t.id = '<turn-id-do-nguoi-van-hanh-chon>'::uuid
ORDER BY t.sequence, i.ordinality;
```

Đối chiếu thêm timeline chỉ method/path/status/time của WPF/API (che ID nhạy cảm, không export Authorization/request bodies), khoảng thời gian dashboard cùng múi giờ và có caller nào khác dùng project. Dữ liệu hiện hữu này giúp xác định số turn/model thành công và lỗi cuối, **vẫn không suy ra chắc số retry HTTP bị thiếu**. Muốn xác nhận chính xác3 attempt của một turn cần phép đo attempt có correlation theo P0 hoặc trace an toàn đã có sẵn ở vận hành. Chỉ thử Gemini thật sau khi người vận hành chủ động cho phép và tự cấu hình môi trường phù hợp; không yêu cầu cung cấp khóa cho review.

## Lệnh, môi trường và kết quả chạy

Đã kiểm Git ngắn, đọc code sắp đo và AGENTS trước build/test. Cluster test riêng PostgreSQL18 tại127.0.0.1:55436, user `log36_test`, data directory `.artifacts/log36-pg`; xác minh `current_database/current_user/data_directory` trước dùng. Tạo DB mới **log36_ai_geminireview_d7c46e1b0f**, kiểm0 bảng public trước chạy. Chỉ bật LOG36 opt-in trong process; gỡ các opt-in khác theo tên biến tìm trong source test, không đọc/in giá trị credential môi trường. Fake API key chỉ là literal fixture, HTTP handler không có fallback network. Không sửa app config, không đọc secrets. Đã dừng cluster do review khởi động sau test; giữ DB test, không drop/reset.

Các lệnh thực chạy từ root (phần khởi động cluster chỉ áp dụng cluster test đã xác minh, không phải hướng dẫn chạy vào DB bất kỳ):

```powershell
git status --short
git branch --show-current
git rev-parse HEAD
rg --files -g AGENTS.md -g '*Ai*' -g '*Gemini*' -g '*Mcp*' src tests database
& 'C:\Program Files\PostgreSQL\18\bin\pg_ctl.exe' -D 'D:\C#\Project\Logistics\.artifacts\log36-pg' -l 'D:\C#\Project\Logistics\.artifacts\log36-gemini-review-20261205\postgres.log' -o '-h 127.0.0.1 -p 55436' -w start
& 'C:\Program Files\PostgreSQL\18\bin\psql.exe' -h 127.0.0.1 -p 55436 -U log36_test -d postgres -At -c "SELECT current_database(),current_user,current_setting('data_directory');"
$runDatabase = 'log36_ai_geminireview_' + [guid]::NewGuid().ToString('N').Substring(0,10)
& 'C:\Program Files\PostgreSQL\18\bin\createdb.exe' -h 127.0.0.1 -p 55436 -U log36_test $runDatabase
& 'C:\Program Files\PostgreSQL\18\bin\psql.exe' -h 127.0.0.1 -p 55436 -U log36_test -d $runDatabase -At -c "SELECT current_database(),current_user,(SELECT count(*) FROM information_schema.tables WHERE table_schema='public');"
# Tên thực nhận được trong lượt review là log36_ai_geminireview_d7c46e1b0f.
# Sau khi gỡ opt-in khác trong riêng process test:
$env:LOGISTICS_LOG36_DISPOSABLE = '1'
$env:LOGISTICS_LOG36_DATABASE_NAME = 'log36_ai_geminireview_d7c46e1b0f'
$env:LOGISTICS_LOG36_REVIEW_OUTPUT = 'D:/C#/Project/Logistics/.artifacts/log36-gemini-review-20261205'
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-gemini-review-bin/' --filter 'FullyQualifiedName~GeminiMechanismReviewTests|FullyQualifiedName~GeminiServiceReviewTests' -v minimal --logger 'trx;LogFileName=Review-Probes-1.trx' --results-directory .artifacts/log36-gemini-review-20261205
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-gemini-review-bin/' --filter 'FullyQualifiedName~AiAssistant' -v minimal --logger 'trx;LogFileName=Ai-Review-Regression.trx' --results-directory .artifacts/log36-gemini-review-20261205
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-gemini-review-bin/' --filter 'FullyQualifiedName~EscapedUnicodeHistoryCanHitContextLimitBeforeAnyHttpAttempt' -v minimal --logger 'trx;LogFileName=Unicode-Context.trx' --results-directory .artifacts/log36-gemini-review-20261205
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-gemini-review-bin/' --filter 'FullyQualifiedName~MissingMapProducesCardsButDoesNotPauseAndRepeatedPrepareBumpsVersion' -v minimal --logger 'trx;LogFileName=Full-Data-Missing-Map.trx' --results-directory .artifacts/log36-gemini-review-20261205
# WPF dùng fake API, không cần LOG36 database opt-in:
dotnet test tests/Logistics.Admin.Wpf.Tests/Logistics.Admin.Wpf.Tests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-gemini-review-bin/' --filter 'FullyQualifiedName~GeminiWpfCallReviewTests|FullyQualifiedName~AiAssistantTests|FullyQualifiedName~AiConversationPresentationTests' -v minimal --logger 'trx;LogFileName=Wpf-Call-Review.trx' --results-directory .artifacts/log36-gemini-review-20261205
dotnet build Logistics.sln -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-gemini-review-bin/' -v minimal
git diff --check
git diff --cached --check
& 'C:\Program Files\PostgreSQL\18\bin\pg_ctl.exe' -D 'D:\C#\Project\Logistics\.artifacts\log36-pg' -m fast -w stop
```

| Lượt chạy | Pass | Fail | Skip |
|---|---:|---:|---:|
| Review-Probes-1, phiên bản probe đầu | 23 | 0 | 0 |
| Ai-Review-Regression,69 ca cũ +27 review mới | 96 | 0 | 0 |
| Unicode-Context, thêm1 ca mới sau lượt trên | 1 | 0 | 0 |
| Full-Data-Missing-Map, chạy lại ca Map với đủ cả giờ lấy/giao | 1 | 0 | 0 |
| Wpf-Call-Review,16 ca cũ +6 review mới | 22 | 0 | 0 |

**119 test khác nhau pass,0 fail,0 skip** ở phạm vi liên quan; không cộng lặp23 probe đầu. Build toàn solution0 warning/0 error. Không chạy lại toàn bộ test solution/Node vì không thay sản phẩm. Một lần compile probe WPF đầu thiếu `using System.IO` đã được sửa trong file review và chạy lại22/22 pass; không có lỗi sản phẩm được sửa trong đợt này.

Probe source: [HTTP/usage instrumentation](../Logistics.IntegrationTests/AiAssistant/Review/GeminiReviewProbe.cs), [mechanism tests](../Logistics.IntegrationTests/AiAssistant/Review/GeminiMechanismReviewTests.cs), [service/DB tests](../Logistics.IntegrationTests/AiAssistant/Review/GeminiServiceReviewTests.cs), [WPF tests](../Logistics.Admin.Wpf.Tests/Review/GeminiWpfCallReviewTests.cs). Các assertion “limit xảy ra” là kết quả tái hiện mong đợi của review, không phải đã tối ưu và hết hiện tượng.

Không stage/add/commit/push/PR/merge. Không triển khai kế hoạch tối ưu. Chưa kiểm chứng request thực tế trên dashboard, usage/token thật, cấu hình runtime/giới hạn project, chất lượng chuỗi tool của Gemini thật, tải nhiều instance hay picker WebView2 thật nối provider.
