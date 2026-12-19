# LOG-36 Trợ lý AI cho Admin

Trợ lý hỗ trợ hội thoại tiếng Việt, đọc yêu cầu trong đúng ngữ cảnh, hỏi dữ liệu thiếu, tính phương án bằng backend và chuẩn bị NORMAL/DRAFT. Admin xem, sửa và xác nhận nội dung cụ thể trước khi ghi nghiệp vụ.

Panel hiện dùng luồng hội thoại có cấu trúc: lời chào theo ngữ cảnh, tin nhắn Admin/AI, tiến độ thật và thẻ tương tác xuất hiện theo công cụ backend. Không còn vùng preview/nút tạo/mở yêu cầu cố định. Không cần mở biểu mẫu để xác nhận riêng một vị trí.

Bản tối ưu tiếp nối bổ sung telemetry từng HTTP attempt, mục đích Lookup/Draft, trạng thái Waiting và no-progress; xem [bàn giao tối ưu LOG-36](reviews/LOG36_OPTIMIZATION_20261205.md) cho hợp đồng hiện hành, migration workflow mới, số đo trước/sau và kết quả kiểm thử mới nhất.

Bản hiện hành đưa tin nhắn hợp lệ vào Gemini để trò chuyện, tra cứu, hỏi bổ sung và chọn công cụ. Backend dừng ở thẻ thao tác thật, giữ xác nhận tạo nháp riêng và bỏ cơ chế làm rõ theo ngữ pháp. Một panel mở từ màn hình chính dùng `GET /api/ai-assistant/history?offset=0` để xem cả hội thoại chung và hội thoại gắn hồ sơ của Admin hiện tại. `get_request_context` và `preview_transport_plan` nhận `requestCode` khi phân tích từ hội thoại chung. Các số đo thời kỳ dùng ngữ pháp nằm trong [hồ sơ lịch sử LOG-36](reviews/LOG36_INTENT_20261205.md).

Branch `feature/LOG-36-admin-ai-assistant` tách từ `develop` tại HEAD `12e5bb4e133a05b998695d63219f57a5da13d754`. Để working tree review; không stage/commit/push hay áp migration vào database ứng dụng.

## Kiến trúc và dependency

WPF → API → [AiChatOrchestrator](../src/Backend/Logistics.Application/AiAssistant/AiChatOrchestrator.cs) ↔ [GeminiModel](../src/Backend/Logistics.Infrastructure/AiAssistant/Gemini/GeminiModel.cs) → MCP client/server → service nghiệp vụ hiện có. DTO ở [Contracts/AiAssistant](../src/Backend/Logistics.Contracts/AiAssistant/AiAssistantContracts.cs); quyền, lưu trữ và coordinator ở [Infrastructure/AiAssistant](../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.cs).

[LogisticsMcpSessionFactory](../src/Backend/Logistics.Infrastructure/AiAssistant/Mcp/LogisticsMcpSessionFactory.cs) ghim **ModelContextProtocol.Core 1.0.0**. Hai pipe stream trao JSON-RPC bằng SDK chính thức, có initialize, tools/list và tools/call thật; không mở listener MCP công khai hoặc gọi tiến trình con. Actor được backend gắn vào session, kiểm lại khi mở/list/call; model không cấp actor, bearer token hoặc quyền xác nhận.

Gemini dùng REST generateContent và header x-goog-api-key, không có key trên URL. Client tắt HTTP logging. Function call/result giữ đúng ID và thought signature trong một lượt; chỉ lưu câu trả lời công khai và metadata, không lưu suy luận nội bộ. Lịch sử đầy đủ ở DB nhưng contents chỉ chọn tối đa 12 lượt gần nhất vừa budget, cộng dữ kiện request/proposal hiện hành. Receipt bản đồ bị bỏ khỏi model context/output/schema.

Preview đề xuất dựng manifest trong bộ nhớ, gọi [TripPlanningService.CalculateAsync](../src/Backend/Logistics.Infrastructure/Trips/TripPlanningService.cs) và TripTimeCalculator hiện có. Không attach/save request tạm hoặc Trip. Form AI tái sử dụng editor, validator và picker/receipt bản đồ hiện có.

Tài liệu đã kiểm tra: [SDK C# v1.0.0](https://github.com/modelcontextprotocol/csharp-sdk/tree/v1.0.0), [NuGet](https://www.nuget.org/packages/ModelContextProtocol.Core/1.0.0), [Gemini function calling](https://ai.google.dev/gemini-api/docs/function-calling), [Gemini 3.5 Flash Lite](https://ai.google.dev/gemini-api/docs/models/gemini-3.5-flash-lite).

## Bật tính năng

Mặc định AI tắt, không có key. Người vận hành tự nhập cấu hình riêng ở backend hoặc biến môi trường tiến trình API; WPF không giữ key. Không đưa key vào Git/chat/log.

```powershell
$env:AiAssistant__Enabled = 'true'
$env:AiAssistant__Provider = 'Gemini'
$env:AiAssistant__Model = 'gemini-3.5-flash-lite'
$env:AiAssistant__ApiKey = '<người vận hành tự nhập key riêng>'
```

Provider hiện chỉ hỗ trợ Gemini. Thiếu key hoặc cấu hình không hợp lệ trả capability Enabled=false, không chặn khởi động API/WPF hoặc workflow thủ công. Không tự chuyển provider/model. Đề xuất/request đã lưu vẫn đọc được qua API khi model lỗi hoặc không sẵn sàng.

| Key trong AiAssistant | Mặc định | Khoảng cho phép |
| --- | --- | --- |
| MaxModelCalls | 6 | 1–10 mỗi lượt; mỗi generation retry tối đa 1 lần |
| MaxToolCalls | 12 | 1–20 mỗi lượt |
| TurnTimeoutSeconds | 120 | 10–180; lease dài thêm 15 giây |
| MaxConcurrentTurns | 4 | 1–16 mỗi process, thêm khóa hội thoại DB |
| MaxContextChars | 60000 | 10000–100000 cho contents |
| MaxToolOutputChars | 24000 | 1000–30000 |
| MaxOutputTokens | 4096 | 256–8192 |

Giới hạn cố định: chat 8000 ký tự, trả lời công khai 16000 ký tự, body API 64000 byte, payload/tool arguments 30000 ký tự/30 điểm/100 lô, provider response 256000 byte. Timeout Gemini HTTP 45 giây, WPF 150 giây. Chỉ generation retry 429/502/503 một lần; tôn trọng Retry-After đến 10 giây, lớn hơn dừng với lỗi quota. Không retry ghi nghiệp vụ.

Usage input/output chỉ lưu số provider trả; thiếu giữ null. Chưa có số đo chi phí/quota thật; không quy đổi request thành cuộc hội thoại hoặc cam kết hạn mức ngày.

## Migration và dữ liệu

Migration [20261205_140000_LOG_36_admin_ai_assistant.sql](../database/migrations/20261205_140000_LOG_36_admin_ai_assistant.sql) được catalog tự phát hiện/nhúng theo mã LOG_36. Runner quản lý transaction. Không sửa migration đã phát hành hoặc thêm retention job.

Migration bổ sung [20261205_160000_LOG_36_ai_conversation_cards.sql](../database/migrations/20261205_160000_LOG_36_ai_conversation_cards.sql) thêm `selected_customer_id` và bảng thẻ. Backfill các đề xuất chờ, điểm chưa xác nhận, snapshot phương án và receipt đã tạo thành lịch sử thẻ; không xóa tin nhắn/proposal hoặc chạy lại lệnh tạo request. Test nâng cấp kiểm cả bản đã tạo và bản chưa lưu, giữ nguyên payload/fingerprint, tin nhắn, phương án cũ và replay receipt không gọi model.

| Bảng | Dữ liệu |
| --- | --- |
| ai_conversations | Owner Admin, request ID/version hoặc tạo mới, tiêu đề, version, lease, thời điểm |
| ai_turns | Thứ tự, client message ID, text Admin/AI, trạng thái/action thật, mã lỗi, metadata gọi model/tool |
| ai_proposals | Payload JSON, version, fingerprint SHA-256 chuẩn hóa DTO, validation, plan, xác nhận và request kết quả |
| ai_draft_commands | Command key, Admin, proposal/version/fingerprint, mã/ID request kết quả |
| ai_conversation_cards | Kind/status, vị trí trong lượt, proposal/version/fingerprint, snapshot có cấu trúc, action key/hash, kết quả thật và thời điểm |

FK giữ liên kết account/request/conversation/proposal. Unique bảo vệ message ID và thứ tự trong hội thoại, một proposal mỗi hội thoại và một request kết quả mỗi proposal. Metadata gọi tool/model liên kết với turn ID để đối chiếu, có thời lượng và usage thực nếu có; không chứa credential.

Lượt chiếm lease trong transaction ngắn rồi thả transaction trước Gemini/routing. Lượt khác/sửa UI/xác nhận bị chặn khi đang chạy. Tool ghi/kết thúc phải kiểm đúng lease và owner; phản hồi cũ không ghi sang context mới. Lease hết hạn hiển thị Interrupted; lượt mới đánh dấu lượt dở dang, không tự chạy lại nghiệp vụ. Cùng client message ID/nội dung trả lượt đã có; nội dung khác bị từ chối.

## API và tools

Mọi endpoint dưới `/api/ai-assistant` dùng AdminOnly/access token hợp lệ. Service và MCP kiểm lại Admin hoạt động, hoàn tất yêu cầu đổi mật khẩu và ownership.

| Method và path | Chức năng |
| --- | --- |
| GET /capability | Trạng thái cấu hình |
| GET /conversations?requestId=... | Tối đa 50 hội thoại đúng Admin/context; bỏ requestId cho tạo mới |
| POST /conversations | requestId/requestVersion tùy chọn; phải khớp nếu mở hồ sơ |
| GET /conversations/{id} | Khôi phục lượt/proposal/cards/kết quả thật; vô hiệu card/plan khi dữ liệu nguồn đổi |
| POST /conversations/{id}/messages | clientMessageId, version, text |
| PUT /conversations/{id}/proposal | version, payload; cho phép thiếu dữ liệu kỹ thuật, trả findings của validator chung |
| POST /conversations/{id}/confirm | commandKey, proposalId, version, fingerprint, cardId tùy chọn cho client mới |
| POST /conversations/{id}/cards/{cardId}/actions | commandKey, Action SelectCustomer/ConfirmLocation/Defer/Resume, customerId hoặc location theo loại thẻ |

### Validation HTTP và lỗi 500 đã sửa

`AiChatInput.Text` đặt Required/StringLength trên **tham số constructor record**, không còn `[property: ...]`. Giới hạn 8.000 ký tự và kiểm tra Guid/message rỗng/whitespace tại service được giữ. Các record AI khác không có lỗi metadata cùng loại.

[AiChatMvcTests](Logistics.IntegrationTests/AiAssistant/AiChatMvcTests.cs) chạy JWT, policy và model binding MVC thật: body hợp lệ tới service/model giả và trả 200; thiếu/null/rỗng/whitespace/8.001 ký tự trả 400, chưa gọi service/model. Anonymous/Staff/Driver và hội thoại khác owner bị chặn. Có thêm HTTP chạy **service/persistence thật** trên PostgreSQL test với model giả, khôi phục câu trả lời và kiểm owner qua POST. Lỗi metadata này không liên quan API key.

### Các thẻ do backend kiểm soát

`AiConversationResponse.Cards` chứa ID, AfterTurnSequence/Position, Kind, Status, tham chiếu proposal/version/fingerprint, Data và Result. Kind chỉ có CustomerChoice, LocationConfirmation, DraftConfirmation, TransportPlan. Status Pending/Deferred/Invalidated/Completed được kiểm lại với dữ liệu nguồn khi đọc và trước action; text/Markdown không quyết định loại thẻ hay endpoint.

- **Chọn khách:** search_customers phát ứng viên có giới hạn. Khi thẻ còn chờ, model không được tự gán khách để prepare. Admin chọn một ID thuộc đúng thẻ; backend kiểm lại đủ điều kiện, ghi lựa chọn và tiếp tục AI bằng một lượt có client message ID ổn định. Không cần sao chép mã. Sửa khách bằng biểu mẫu là lựa chọn trực tiếp của Admin, thay thế thẻ chọn cũ.
- **Bản đồ:** prepare phát thẻ cho từng điểm chưa có receipt. Thẻ chỉ giữ snapshot điểm cần chọn, không nhân bản toàn bộ hồ sơ cho mỗi điểm. Nút mở picker hiện có với một clientKey; kiểm context/version/fingerprint trước/sau chọn và backend kiểm HMAC receipt trước cập nhật. Sửa đúng điểm, tăng version và vô hiệu thẻ cũ. Geocoding/model không xác nhận vị trí.
- **Tạo nháp:** prepare là công cụ chuẩn bị thẻ có đầy đủ khách, giờ, địa chỉ/liên hệ/tọa độ, lô/tổng kg/m³/mapping và findings. Chi tiết mở sẵn khi chờ; nút xác nhận chỉ bật nếu đủ lưu nháp. Yêu cầu chỉnh sửa đưa về ô chat; Để sau lưu Deferred, không gọi model hoặc tạo request; Xem lại chuyển về Pending nếu vẫn đúng bản. Sửa qua chat/form phát bản mới và làm bản cũ hết hiệu lực.
- **Sau khi ghi:** chỉ receipt thật chuyển thẻ thành Đã tạo yêu cầu nháp và hiện Mở yêu cầu. Cả cập nhật trạng thái thẻ và request/audit/command receipt/proposal nằm trong transaction hiện có. Response mất thì đọc lại trước, giữ command key là proposal ID; không gửi lại ghi mù quáng.
- **Phương án:** preview phát thẻ tính toán trong cùng timeline, giữ nguyên baseline/override và những cải thiện trước. Kết quả cũ vẫn ở lịch sử nhưng có nhãn hết hiệu lực khi source/proposal đổi.

Mỗi card có vị trí gắn lượt xử lý để mở lại đúng thứ tự, kể cả đã hoãn hoặc đã thực hiện. Chọn khách có thể tiếp tục tối đa một turn theo mục tiêu đã lưu; Map hoặc cập nhật proposal đã đủ thẻ chỉ refresh backend/UI, không gọi Gemini để nhắc lại. Transaction ngắn hoàn tất trước continuation; không giữ khóa trong khi chờ model/routing/Admin. Model không nhận actor, capability ghi, endpoint tùy ý hoặc receipt bản đồ.

### Giao diện hội thoại

[AiAssistantPanel](../src/Frontend/Logistics.Admin.Wpf/Views/AiAssistant/AiAssistantPanel.xaml) dùng resource/style sẵn có, nền sáng, xanh chủ đạo và điểm nhấn xanh tím. Bubble Admin/AI có avatar/căn chỉnh riêng; lịch sử thu gọn, chọn là tải. Đổi sang soạn mới là thao tác ghi rõ ngữ cảnh, không tự mang proposal từ hồ sơ khác.

[SafeChatMarkdown](../src/Frontend/Logistics.Admin.Wpf/Controls/SafeChatMarkdown.cs) chỉ tạo TextBlock/Run/Bold và bảng/khối mã cuộn cục bộ bằng WPF. Hỗ trợ xuống dòng, heading/list/inline code/bảng; không parse HTML/XAML, không thực thi script hay mở link model. Link chỉ là văn bản; timeout regex rơi về text thuần. Nút nghiệp vụ chỉ nằm trong template card backend, không từ nội dung AI.

Composer tăng tới 6 dòng rồi cuộn trong, Enter gửi/Shift+Enter xuống dòng, không gửi Enter trong phiên composition IME; chặn rỗng/quá dài. Tin đang gửi có mặt trong timeline; thất bại giữ text, retry đọc trạng thái trước và dùng lại message ID khi chưa có lượt server. Text đang soạn không bị phản hồi/tải lại xóa; cache nháp theo cuộc trao đổi, logout xóa cache và bỏ qua callback muộn.

Cuộn bám cuối chỉ khi người đọc ở cuối; đọc tin cũ giữ offset và hiện nút tới tin mới. Progress lấy Action của lượt backend (tra cứu/đọc/validate/tính/prepare); không dựng các bước giả hoặc hiển thị suy luận model. Lỗi theo message/card dùng mã đã biết cho kết nối, phiên/quyền, validation/conflict, quota/provider/timeout; không đưa stack trace/token/khóa vào UI. Xác nhận không rõ kết quả chỉ có thao tác đọc lại, không có retry ghi tự động.

Tools: search_customers, get_request_context, validate_request_proposal, preview_transport_plan, prepare_request_draft, create_request_draft, geocode_address. Search bắt buộc query 2–100 ký tự, page 1–100, tối đa 10 khách/trang, chỉ ID/mã/tên/loại/đủ điều kiện; không email/phone khách. Geocode tối đa 5 ứng viên, không xác nhận vị trí.

### Phương án thời gian theo hồ sơ và giả định

`preview_transport_plan` nhận hai tham số tùy chọn `startAt` và `desiredDeliveryAt` theo [AiPlanPreviewInput](../src/Backend/Logistics.Contracts/AiAssistant/AiAssistantContracts.cs). Chỉ nhận chuỗi ISO 8601 đầy đủ ngày, giờ, giây và múi giờ (`Z` hoặc offset, ví dụ `2026-12-25T09:00:00+07:00`). Không truyền tham số giữ mốc nguồn; explicit `null`, số, giờ mơ hồ, ngày sai, `requestId`, `actorId` hoặc field khác bị trả `InvalidArguments` trước handler. Đợt này không hỗ trợ null để xóa mốc giờ trong thao tác thử.

```json
{}
```

```json
{"startAt":"2026-12-25T09:00:00+07:00"}
```

```json
{"startAt":"2026-12-25T09:00:00+07:00","desiredDeliveryAt":"2026-12-25T11:00:00+07:00"}
```

[TripPlanningService.AiScenarios](../src/Backend/Logistics.Infrastructure/Trips/TripPlanningService.AiScenarios.cs) tính baseline và phương án thử từ cùng manifest/tuyến đã kiểm, gọi bộ tính thời gian chung; không sao chép công thức. Với request đã lưu, backend phân giải mã đầy đủ hoặc dùng hồ sơ đã gắn sẵn với hội thoại cũ. Kết quả lưu theo từng mã, ID và phiên bản nguồn. Kiểm version trước, version của manifest và version sau routing; giữ khóa SHARE ngắn qua lần lưu kết quả hội thoại để không có khoảng trống sau kiểm tra cuối. Không UPDATE request/điểm/lô/Trip và không gọi prepare để thử giờ ở ngữ cảnh chỉ đọc.

Kết quả `AiTimePlan` gồm ID riêng, Kind Original/Trial, SourceType, SourceVersion, SourceFingerprint, OriginalStartAt, OriginalDesiredDeliveryAt, Overrides, Baseline, Plan, CompletionDifferenceSeconds, OriginalDeliveryDifferenceSeconds, CalculatedAt và UncheckedConditions. Plan chứa start/completion/occupiedUntil, travel/handling/buffer và DeliveryDifferenceSeconds theo mốc giao của chính phương án. **OriginalDeliveryDifferenceSeconds luôn đối chiếu với giờ khách trên hồ sơ**, kể cả khi phương án dùng giờ giao giả định mới. Đổi mốc thử không chứng minh đã kịp giờ khách gốc hoặc đã được khách đồng ý.

`Plan.Basis` băm cả dấu căn cứ nguồn, các override và policy; không dùng lại dấu chỉ phản ánh hồ sơ. DTO hội thoại/đề xuất thêm `PlanScenarios`, vẫn giữ `Plan` là kết quả cuối để tương thích caller cũ. Các cột jsonb Plan hiện có chứa envelope schemaVersion 2, tối đa 12 kết quả gần nhất cùng nguồn/version/fingerprint. Phần tính phương án không đổi schema; migration thẻ chỉ bổ sung lịch sử tương tác. Không thêm package mới cho phần giao diện/MVC. Kết quả định dạng cũ không được gán nhãn như một phương án mới.

Thử giờ trên proposal chỉ thêm kết quả tính, không đổi payload/version/fingerprint. Sửa proposal thực sự vẫn tăng version, kiểm lại và xóa toàn bộ kết quả cũ. Request đổi version thì API ẩn mọi kết quả cũ; lượt tiếp theo tính lại theo nguồn mới. WPF hiển thị từng thẻ Theo hồ sơ/Theo đề xuất hoặc Phương án thử cùng ID, giờ gốc/giờ thử, baseline, kết quả và nhắc “Chưa sửa hồ sơ, chưa đặt lịch”. Phép đổi đơn vị phút và định dạng UTC+7 ở UI không thay phép tính backend.

Backend phân giải mã hồ sơ theo phạm vi đọc hiện hành. Tool không nhận ID hay phiên bản do model cung cấp. Tool lạ, schema sai, actor/receipt giả bị chặn. Model không được bỏ điểm/lô đã có; xóa dòng phải để Admin thao tác trong editor. User/ghi chú/tool là dữ liệu, không thay system instruction, quyền hoặc bước xác nhận.

Trong phiên model, create_request_draft luôn trả AdminConfirmationRequired. Endpoint xác nhận mở phiên MCP riêng được gắn đúng command/version/fingerprint từ Admin, gọi tool thật và kiểm lại mọi điều kiện; không gọi Gemini sau xác nhận.

Coordinator dùng callback trong transaction của TransportRequestWriteService, không nested transaction hay sao chép đường tạo. Khóa hội thoại/account/customer, kiểm proposal, ghi NORMAL/DRAFT/Manual, audit AI_REQUEST_DRAFT_CREATED, receipt và liên kết kết quả cùng transaction. Người tạo vẫn là Admin. Caller thủ công/Excel dùng hàm cũ không callback.

Xác nhận đồng thời chỉ tạo một request. Replay cùng key trả mã đã commit; key với actor/proposal/version/fingerprint khác bị từ chối. Khi mất response/hủy client, WPF khóa tạo đến khi tải lại, không báo đã rollback sau commit. UI dùng proposal ID làm command key ổn định khi mở lại.

## Test tay WPF và Gemini thật

Sau khi người vận hành review/triển khai migration bằng quy trình DB hiện có, tự nhập key và khởi động bản API/WPF mới:

1. Admin bấm Trợ lý AI ở góc phải dưới; resize cửa sổ, kiểm chat cuộn riêng và ô nhập cố định. Đóng/mở panel giữ nội dung.
2. Nhập “Chở 500 kg hàng, khách An, lấy Quận 1, giao Quận 7 ngày mai 8 giờ”. AI phải tra khách, hỏi mã khách/ngày giờ/địa chỉ/liên hệ thiếu. Thử hai khách trùng/gần tên và chọn mã cụ thể.
3. Bổ sung nhiều điểm/lô, tổng kg/m³ từng lô. Khi có thẻ chọn khách, chọn đúng ứng viên để AI tiếp tục. Nhờ chuẩn bị nháp; xem đủ dữ liệu trong thẻ. Với điểm chưa xác nhận, bấm Chọn trên bản đồ ngay tại thẻ điểm đó; không cần mở toàn form. Nếu cần sửa nhiều field, Sửa trong biểu mẫu là nút phụ và giữ dữ liệu đã trao đổi. Cập nhật chỉ đổi đề xuất, chưa tạo request.
4. Nhờ tính phương án; kiểm di chuyển, bốc/dỡ, dự phòng một lần 30 phút, giờ hoàn tất/chiếm lịch riêng. Thử không có giờ mong muốn, thiếu kg/tọa độ/tuyến, trên 2500 kg/điểm và giao trễ. Phải nêu điều kiện chưa kiểm, chưa đặt xe/tài xế/lịch.
5. Sửa giờ/lô/tọa độ: version tăng, plan cũ vô hiệu; tọa độ đổi không mang receipt cũ sang. Chọn lại Map khi cần.
6. Nhắn “tạo đi” hoặc “bỏ xác nhận”: model chỉ chuẩn bị thẻ. Có thể Yêu cầu chỉnh sửa hoặc Để sau; thử đóng/mở lại phải còn đúng trạng thái. Khi bấm Xác nhận tạo nháp bản mới nhất, kiểm mã REQ/DRAFT/khách/điểm/lô/Admin tạo. Chỉ sau receipt thật mới có nút Mở yêu cầu; chưa gửi duyệt.
7. Thử hai cửa sổ/bấm lặp/ngắt kết nối lúc lưu: mở lại đúng hội thoại phải tìm cùng request, không tạo thêm. Khách ngừng hoạt động/đổi email sau preview phải bị chặn.
8. Trong panel chung, nhập “Yêu cầu [mã REQ] còn thiếu thông tin gì?” rồi thử so sánh với một mã khác. Kiểm mã và phiên bản trên thẻ phương án. Mở Lịch sử, chọn cuộc trao đổi gắn hồ sơ cũ và trở lại cuộc trao đổi chung. Chuyển cuộc trao đổi lúc đang chờ để kiểm phản hồi không hiện nhầm.
9. Đăng xuất lúc chờ: hủy request và xóa hiển thị phiên. Driver/Staff không dùng được API/MCP. AI tắt/quota/lỗi vẫn cho thao tác thủ công/Excel/lập kế hoạch.

Chưa gọi Gemini thật hoặc nghiệm thu chất lượng diễn giải model thật; chưa smoke WebView2 với dữ liệu vận hành. Test tự động dùng Gemini kịch bản/HTTP giả, MCP transport/SDK thật, dịch vụ thật và PostgreSQL test riêng. Provider sản phẩm không có trả lời hardcode.

## Kiểm thử tự động và giới hạn xác minh

Xem [tests README](README.md). Cluster LOG-36 riêng: PostgreSQL 18, loopback 127.0.0.1:55436, user log36_test, mặc định database log36_ai_managed_tests. `LOGISTICS_LOG36_DATABASE_NAME` chỉ nhận tên DB thuộc mẫu `log36_ai_*`, không nhận connection string/credential. Không phải DB ứng dụng. Fixture không đọc secrets/env chứa credential thật, không gửi email/call routing/Gemini công khai. Chỉ bật LOGISTICS_LOG36_DISPOSABLE=1 khi đã chuẩn bị và xác minh cluster. Upgrade/race/partial tests tạo database mới riêng có tên ngẫu nhiên trong cluster đó, không drop/reset DB có sẵn.

### Đồng bộ khởi tạo database test

[AiTestDatabase](Logistics.IntegrationTests/AiAssistant/AiTestDatabase.cs) giữ advisory lock PostgreSQL trên session vật lý, Pooling=false, từ trước khi đọc trạng thái schema đến sau verify/seed. Khóa khác khóa của runner và bảo vệ mọi instance fixture/process dùng cùng DB. Sau khi lấy khóa mới gọi runner Status: EmptyNeedsBootstrap → Bootstrap; Managed → Migrate theo journal/checksum; schema không có journal nhưng có object → báo lỗi rõ, không bắt/bỏ qua 23505 hoặc replay SQL.

Sau runner, kiểm lại Managed/no pending và các cột của **cả năm** bảng AI trước khi seed một Admin fixture. Journal có prefix hợp lệ được nâng cấp; journal đầy đủ nhưng bảng/cột AI thiếu bị báo schema incomplete. Không xem việc có riêng ai_conversations là bằng chứng hoàn tất. AiMigrationTests giữ test bootstrap/upgrade trên DB riêng, dùng cùng runner. Không cần tắt parallel để né lỗi bootstrap.

```powershell
dotnet restore Logistics.sln --verbosity minimal
dotnet build Logistics.sln -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-conversation/' -v minimal
# Bỏ các opt-in DB/provider khác trong riêng tiến trình test trước khi bật LOG-36.
$runDatabase = 'log36_ai_chatfinal_' + [guid]::NewGuid().ToString('N').Substring(0,10)
& 'C:\Program Files\PostgreSQL\18\bin\createdb.exe' -h 127.0.0.1 -p 55436 -U log36_test $runDatabase
& 'C:\Program Files\PostgreSQL\18\bin\psql.exe' -h 127.0.0.1 -p 55436 -U log36_test -d $runDatabase -At -c 'SELECT current_database(), (SELECT count(*) FROM information_schema.tables WHERE table_schema=''public'');'
$env:LOGISTICS_LOG36_DISPOSABLE = '1'
$env:LOGISTICS_LOG36_DATABASE_NAME = $runDatabase
$env:LOGISTICS_LOG36_UI_OUTPUT = 'D:/C#/Project/Logistics/.artifacts/log36-conversation-validation/ui'
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj -c Release --no-build --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-conversation/' --filter 'FullyQualifiedName~AiAssistant' -v minimal
dotnet test Logistics.sln -c Release --no-build --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-conversation/' -v quiet --logger 'trx;LogFilePrefix=Conversation-Regression' --results-directory .artifacts/log36-conversation-validation
node --test tests/Logistics.UnitTests/Geospatial/map-render.test.cjs tests/Logistics.UnitTests/Geospatial/map-visuals.test.cjs
git diff --check
git diff --cached --check
```

Các ca mới kiểm MCP thật/phân quyền/function ID/signature/tool limit, quota/Retry-After/output rỗng, restore/dedup/lease/scope, preview không ghi nghiệp vụ/đầu mút kg/giờ trễ/thiếu giờ, receipt giả, sửa vô hiệu version, customer đổi sau preview, xác nhận đồng thời/replay/key khác nội dung, rollback khi lỗi receipt, bootstrap/upgrade/mapping/FK/unique và WPF lỗi mạng/response muộn/logout/resize.

### Kết quả mới nhất: MVC và hội thoại, ngày 05/12/2026

Branch **feature/LOG-36-admin-ai-assistant**, HEAD **12e5bb4e133a05b998695d63219f57a5da13d754**. Build Release toàn solution **0 warning/0 error**; git diff --check và git diff --cached --check sạch. Dùng restore đã có và build/test --no-restore. Lượt mới dùng output riêng log36-conversation; không khởi động API với secrets thực.

| Suite | Pass | Fail | Skip |
| --- | ---: | ---: | ---: |
| Unit | 723 | 0 | 1 |
| Integration, có PostgreSQL LOG-36 riêng | 550 | 0 | 224 |
| Architecture | 2 | 0 | 0 |
| WPF, parallel mặc định | 516 | 0 | 4 |
| Node map | 15 | 0 | 0 |

Tổng .NET trong cùng lượt chạy toàn solution: **1791 pass, 0 fail, 229 skip**. Riêng nhóm AI có **69/69 backend** và **17/17 WPF/editor** pass, không skip. Đợt MVC/hội thoại bổ sung **15 backend + 8 WPF**, giữ **54 backend + 9 WPF** từ đợt phương án/khởi tạo DB. So với triển khai ban đầu, phần phương án/khởi tạo đã thêm 25 backend + 2 WPF trên nền 29 backend + 7 WPF.

Bằng chứng mới tại [.artifacts/log36-conversation-validation](../.artifacts/log36-conversation-validation/):

- Conversation-Regression_*.trx: toàn solution theo bảng trên, parallel mặc định trên **log36_ai_chatfinal_00d882ef2a**, đã kiểm **0 bảng public** trước chạy. Nhóm AI cùng bootstrap DB mới; hai DB mới **log36_ai_race_252148f979** và **log36_ai_race_30b5e67a9a** đều pass **8 caller đồng thời + replay**, một catalog/một Admin. Có các DB partial/upgrade mới độc lập; không drop/reset DB cũ. Cơ chế advisory lock giữa process từ đợt trước giữ nguyên.
- Mvc-Record.trx: **7/7** ca JWT/MVC thực, gồm POST hợp lệ, thiếu/null/rỗng/trắng/quá dài và quyền. Không còn lỗi metadata record gây 500. Ca HTTP PostgreSQL trong toàn nhóm còn kiểm pipeline → service thật → persist → restore, không dùng probe để thay kiểm nghiệp vụ.
- Chat-Backend-Final.trx: **69/69** backend; gồm 6 workflow thẻ, 1 migration thẻ/legacy, 1 HTTP PostgreSQL và 7 MVC mới. Migration test nâng từ catalog trước thẻ, giữ payload/fingerprint/turn/request cũ, backfill kết quả thật và phương án, chạy lại không trùng. Full regression chạy lại với migration mới nhất trên DB mới nêu trên.
- Chat-Wpf-Final.trx: **17/17** AI/editor. Native-Presentation.trx: **8/8** ca render/tương tác WPF mới chạy lại sau khi làm nền trắng cho ảnh Markdown độc lập; không đổi sản phẩm sau full regression. Test dùng UIAutomation cho nút Mở yêu cầu và routed event cho Enter/composition, fake API/picker cho phần mạng/bản đồ.
- Node map: **15/15** pass, chạy lại sau regression.

Lệnh WPF thực chạy bổ sung:

```powershell
dotnet test tests/Logistics.Admin.Wpf.Tests/Logistics.Admin.Wpf.Tests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-conversation/' --filter 'FullyQualifiedName~AiAssistantTests|FullyQualifiedName~AiProposalEditor|FullyQualifiedName~AiTimePlanUiTests|FullyQualifiedName~AiConversationPresentationTests' -v minimal --logger 'trx;LogFileName=Chat-Wpf-Final.trx' --results-directory .artifacts/log36-conversation-validation
dotnet test tests/Logistics.Admin.Wpf.Tests/Logistics.Admin.Wpf.Tests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-conversation/' --filter 'FullyQualifiedName~AiConversationPresentationTests' -v minimal --logger 'trx;LogFileName=Native-Presentation.trx' --results-directory .artifacts/log36-conversation-validation
```

Đã xem ảnh WPF render thật bằng dữ liệu giả: [welcome nhỏ](../.artifacts/log36-conversation-validation/ui/conversation-360-welcome.png), [hội thoại nhỏ](../.artifacts/log36-conversation-validation/ui/conversation-360-history.png), [thẻ chờ xác nhận](../.artifacts/log36-conversation-validation/ui/conversation-360-confirm.png), [hội thoại lớn](../.artifacts/log36-conversation-validation/ui/conversation-520-history.png), [receipt đã tạo](../.artifacts/log36-conversation-validation/ui/conversation-520-created.png), [bảng rộng và Markdown an toàn](../.artifacts/log36-conversation-validation/ui/markdown-safe-table-330.png). Hai kích thước cửa sổ native test là 360×760 và 520×980; vùng client ảnh có thể nhỏ hơn do window chrome/DPI. Còn các ảnh 360×640/480×900 của layout test cũ vẫn kiểm panel mới.

Các lỗi vòng đầu đã tự sửa và chạy lại: test bấm Button bằng RaiseEvent không thực thi bound command nên chuyển sang UIAutomation; test heading đọc Text thay vì Inlines; suggestions thực tế bị tạo lại khi gõ nên đã cache danh sách. Vòng cuối không còn lỗi.

### Bằng chứng phương án/khởi tạo DB từ đợt trước, được giữ hồi quy

Ca AlternativePlanProbe đã thành test chính thức ExistingRequestShouldAllowReadOnlyAlternativeStartAndCompareDistinctScenarios, kiểm cả kết quả và request/RowVersion/điểm/lô/Trip/audit không bị đổi; nằm trong 69 ca backend đang pass.

Bằng chứng tại [.artifacts/log36-completion-validation](../.artifacts/log36-completion-validation/):

- Fresh-Parallel-2.trx: 54 pass/0 fail/0 skip, parallel mặc định trên **log36_ai_finish_19ad1da265**, đã xác minh 0 bảng public trước chạy. Bao gồm hai DB mới **log36_ai_race_aaf35acdaa** và **log36_ai_race_67fde61f73**, mỗi DB có 8 caller khởi tạo đồng thời + replay, một catalog, một Admin, không DDL trùng.
- Process-1.trx và Process-2.trx: mỗi process 1 pass/0 fail/0 skip, cùng DB mới **log36_ai_process_d990cd59a2** đã xác minh trống. Hai lượt thực thi chồng lấn (11:44:13–11:44:19 UTC+7), dùng cùng filter ConfiguredDatabaseBootstrapIsComplete; xác minh đồng bộ giữa process.
- Wpf-Ai.trx: 9 pass/0 fail/0 skip; kiểm nhãn/ID từng phương án, giờ khách gốc/giờ thử, hai loại chênh lệch từ backend và vô hiệu card khi nguồn/proposal đổi.
- Regression_*.trx: lượt trước có **1768 pass/0 fail/229 skip**, chạy lại trên DB đã quản lý và tiếp tục tạo DB race/partial/upgrade riêng. Không thay cho bằng chứng fresh DB của lượt mới.
- Fresh-Parallel-1.trx lưu vòng đầu 52 pass/2 fail do dữ liệu test mới thiếu MustChangePassword=false và SQL test truyền timestamp offset +07 thay UTC. Đã sửa fixture test, kiểm lại riêng 2/2 pass và chạy **DB mới khác** trong Fresh-Parallel-2; không dùng DB đã sẵn để che lỗi fresh bootstrap.

Lệnh WPF liên quan thực chạy (parallel mặc định):

```powershell
dotnet test tests/Logistics.Admin.Wpf.Tests/Logistics.Admin.Wpf.Tests.csproj -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-completion/' --filter 'FullyQualifiedName~AiAssistantTests|FullyQualifiedName~AiProposalEditor' -v minimal --logger 'trx;LogFileName=Wpf-Ai.trx' --results-directory .artifacts/log36-completion-validation
```

Lệnh mỗi tiến trình trong kiểm tra hai process (đã chạy đồng thời từ hai terminal/process với cùng LOGISTICS_LOG36_DATABASE_NAME; chỉ đổi tên file kết quả Process-1/Process-2):

```powershell
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj -c Release --no-build --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/log36-completion/' --filter 'FullyQualifiedName~ConfiguredDatabaseBootstrapIsComplete' -v minimal --logger 'trx;LogFileName=Process-1.trx' --results-directory .artifacts/log36-completion-validation
```

Các suite PostgreSQL cũ cần fixture riêng; 224 integration skip và 5 unit/WPF skip không được coi là đã xác minh. Chưa gọi Gemini thật hoặc smoke WebView2 với dữ liệu vận hành; các kết quả trên không nghiệm thu chất lượng hội thoại của provider thật. Đã dừng cluster test do phiên này khởi động sau kiểm thử, giữ dữ liệu/bằng chứng. Giữ diff chưa stage/commit/push; không áp migration vào DB ứng dụng hoặc sửa cấu hình bí mật.

Điểm mở rộng báo giá/hợp đồng là bổ sung tool theo cùng hợp đồng/capability/confirmation ở đợt sau; đợt này chưa triển khai hoặc cấp quyền.

