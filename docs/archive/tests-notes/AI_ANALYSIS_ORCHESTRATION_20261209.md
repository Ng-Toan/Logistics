# LOG-36 — điều phối tác vụ phân tích trên proposal/request

## Git và phạm vi

Branch `feature/shared-depot-route-planning`, HEAD `9b6f51ba349e26b2b71a8d325f220e31df2acd56`. Giữ working tree có sẵn (liên hệ, clientKey, Kho/tuyến chung, scenario, bỏ thể tích, cập nhật thẻ vị trí). Không đổi branch/reset/stash/stage/commit/push/PR/merge; không cập nhật database ứng dụng hoặc migration. Diff toàn workspace có cả công việc trước task; dùng `git diff` và các file mới để review, không coi toàn bộ diff là phần sửa này.

Không sửa bộ tính tuyến, thời gian, ca, tải trọng hoặc điều kiện phân công để xử lý lỗi hội thoại. Tool mới gọi lại `PreviewScenarioToolAsync` và dịch vụ lập kế hoạch hiện hành.

## Nguyên nhân đã chứng minh và phần chưa xác minh

1. Trong [orchestrator](../src/Backend/Logistics.Application/AiAssistant/AiChatOrchestrator.cs), `AwaitingConfirmation` trước đây kết thúc lượt ngay, phát lời nhắc nháp và ghi `ToolSkipped` cho phần còn lại của batch. Vì vậy một tool xem/chuẩn bị nháp có thể nuốt nhu cầu đọc/phân tích phía sau, dù backend hỗ trợ phân tích proposal.
2. Context đã có payload proposal nhưng chưa biểu diễn riêng capability, readiness theo dữ kiện, tác vụ và nguồn. Cùng với tool `present_request_result` dành cho nháp, thiếu ranh giới đọc lại phương án làm model dễ chọn sai công cụ hoặc phát điều kiện giả về mã yêu cầu.
3. Lớp ground cũ kiểm phát ngôn/thẻ nháp, không kiểm đủ lời từ chối do thiếu mã hoặc lời báo đã tính/kiểm tài xế khi chưa có kết quả backend.

Chưa có telemetry đầy đủ của từng lượt thật trong ảnh; không kết luận model ở từng ảnh đã gọi chính xác tool nào. Không coi lượt gián đoạn do chuyển chat là nguyên nhân của lời từ chối sau đó. Bằng chứng thực thi ở đây đến từ fixture cố tình trả sai lời/sai tool, không phải từ Gemini thật.

## Luồng sau sửa

| Tình huống | Hành vi |
|---|---|
| Tính/tối ưu proposal chưa lưu | `analyze_transport`, `source=Proposal`, Calculate/Optimize; dùng backend chung, trả thẻ phương án thật hoặc finding thật. Không cần lưu nháp để có mã. |
| Xem lại tuyến đã tính | Review đọc scenario còn hiệu lực, trả tham chiếu thẻ đã có, provider calls bằng 0; UI có nút dẫn tới đúng thẻ, không tạo thẻ kế hoạch trùng. |
| Nhắc xác nhận nháp thay cho tính tuyến | Guard phát `AnalysisTaskMismatch`, cho một lần sửa trong budget hiện có; không thực thi tool nháp sai tác vụ. Batch đọc/phân tích không bị bỏ chỉ vì chờ xác nhận nháp. |
| Kiểm tài xế trước lưu nháp | Drivers dùng proposal hoặc scenario đã xác định, gọi evaluator chung. Nếu chưa có scenario thì tính từ nguồn hiện hành. Không đòi hợp đồng/cọc/mã yêu cầu như điều kiện phân tích. Không giữ chỗ/phân công. |
| Tối ưu và kiểm tài xế cùng lượt | Optimize + `checkDrivers=true`, một tool gọi đường dùng chung với cả suggestOrder/checkDrivers. |
| Nhiều scenario chưa rõ | Trả lựa chọn có ID/giờ/nguồn và hỏi lại; không tự chọn mới nhất một cách tùy tiện. |
| Scenario lỗi thời/khác cuộc trao đổi/khác nguồn | Từ chối tham chiếu, giữ context; chỉ tính mới khi ý Admin rõ. |
| Cần chọn khách/xác nhận vị trí thật | Giữ các điểm chờ thật và lý do `ToolSkipped`; không tự xác nhận hoặc bỏ qua validation. |
| Xem/xác nhận nháp đúng tác vụ | Giữ công cụ/luồng xác nhận riêng, version/fingerprint/card, transaction, quyền và idempotency. Chat không được tự lưu. |

## Thiết kế và kiểm chứng

- [Context](../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.cs) cấp nguồn mặc định, định danh/phiên bản/fingerprint proposal, nguồn request gắn chat, scenario hiện hành và policy, capability chỉ đọc, readiness từ validator chung, điểm chưa xác nhận và mốc giờ. Capability khác với đủ dữ kiện; trạng thái thẻ nháp không khóa phân tích.
- [Công cụ phân tích](../src/Backend/Logistics.Infrastructure/AiAssistant/AiAssistantService.Analysis.cs) có action/source/scenario rõ ràng, kiểm quyền/nguồn/version/policy và Kho hiện hành. Review đọc thẻ, không gọi provider hoặc tạo bản sao. Request chỉ dùng mã chỉ định hoặc hồ sơ gắn chat; đọc một request khác không đổi nguồn proposal đang soạn.
- [Guard hội thoại](../src/Backend/Logistics.Application/AiAssistant/AiAnalysisTurn.cs) chỉ kiểm sự nhất quán, không là bộ điều phối nghiệp vụ hoặc quyền ghi. Các tín hiệu diễn đạt là gợi ý có ngữ cảnh để phát hiện kết thúc sai; lựa chọn task/source còn được khai báo qua tool có cấu trúc và kiểm bằng kết quả backend. Không tự chạy tính tuyến từ từ khóa. Cách nói ngoài từ vựng gợi ý vẫn dùng structured tool được; có test viết tắt và test task chỉ được biết sau tool selection. Lời chào/tra cứu/câu phủ định/soạn yêu cầu có nhắc tên tài xế không bị ép sang lập kế hoạch.
- Phát hiện từ chối sai “cần mã/tạo nháp trước”, chỉ nhắc xác nhận thay phân tích hoặc báo đã tính/kiểm khi kết quả backend chưa hỗ trợ. Bổ sung một lần sửa với lỗi/tác vụ/nguồn/capability có cấu trúc, dùng chung cờ/budget recovery hiện có; không có model phân loại riêng cho mọi tin nhắn, không tăng `MaxModelCalls=6` hoặc `MaxToolCalls=12`. Không tiến triển thì dừng với lỗi xử lý, không bịa điều kiện nghiệp vụ.
- Structured draft recovery không được thay một nhu cầu phân tích đã nhận diện thành trích xuất proposal. Các early return cho chọn khách/vị trí thật vẫn giữ; receipt đã commit không bị giả mạo hoặc xóa.
- [DTO](../src/Backend/Logistics.Contracts/AiAssistant/AiAssistantContracts.cs) thêm tham chiếu phương án đã xác minh và metadata task/source/recovery. Khi tải lại, chỉ phát tham chiếu nếu thẻ/nguồn còn hiệu lực; kiểm lại nguồn khi kết thúc lượt, kể cả Review không tạo thẻ mới.
- WPF hiện nút **Xem lại phương án đã tính** trỏ tới thẻ cũ; không tạo thêm thẻ phương án. Renderer chuyển token mũi tên LaTeX phổ biến thành `→` ở văn bản, giữ vùng code như dữ liệu.
- Telemetry lưu task/source an toàn, fingerprint nguồn, tool/error/skip/recovery và số model/HTTP/tool/routing/matrix calls. Review báo 0 provider calls của lượt hiện hành thay vì lấy số lịch sử từ assessment. Không thêm credential hoặc toàn bộ PII vào log.

## Môi trường và lệnh đã chạy

Profile Testing trống, environment tiến trình con được xóa; không đọc User Secrets/.env/credential thật. Fake model, fake HTTP/routing, không gọi Gemini/Photon/OSRM công khai. Dùng duy nhất cluster test thuộc task đã xác minh: `log36_ai_weight_only`, user `log36_test`, loopback `55436`, data directory `.artifacts/volume-validation/ai-data`. Không dùng database ứng dụng. Các thay đổi schema trong fixture chỉ áp vào database test đã xác minh theo cơ chế có sẵn.

Runner cục bộ `.artifacts/Run-WeightOnly.ps1`:

```powershell
& ./.artifacts/Run-WeightOnly.ps1 ResumeAi
& ./.artifacts/Run-WeightOnly.ps1 Build -Output analysis-final
& ./.artifacts/Run-WeightOnly.ps1 TestCards -Output analysis-final
& ./.artifacts/Run-WeightOnly.ps1 Test -Output analysis-final -Filter 'FullyQualifiedName~Logistics.UnitTests|FullyQualifiedName~AiConversationPresentationTests|FullyQualifiedName~Quote_views_render_with_local_resources_and_keep_footer_visible_at_small_size'
git diff --check
# Tắt cluster test sau khi hoàn tất:
& ./.artifacts/Run-WeightOnly.ps1 StopAi
```

Binary Release từ `.artifacts/analysis-final/Release/net10.0/` và WPF `.artifacts/analysis-final/Release/net10.0-windows/`; build/test `--no-restore`, test `--no-build`, output tách riêng để không đụng tiến trình ứng dụng đang chạy. Log/TRX ở `.artifacts/volume-validation/`, các lượt `analysis-*` và `location-card-results/` (tên runner giữ từ bước trước).

Kết quả hồi quy đã ghi nhận (không cộng trùng giữa các lượt):

| Lượt | Pass | Fail | Skip | Ghi chú |
|---|---:|---:|---:|---|
| Build Release toàn solution | Thành công | 0 error | — | 0 warning |
| AI đầy đủ trên binary `analysis-final` | 253 | 1 | 0 | Ca fail là timeout mở kết nối Npgsql trong test đọc thẻ/receipt, không phải assertion nghiệp vụ. |
| Kiểm lại riêng ca đọc thẻ/receipt | 1 | 0 | 0 | Không đổi timeout/assertion; cùng binary, TRX `location-cards_net10.0_20261209170016.trx`. Toàn bộ 254 ca nhóm AI đã có kết quả pass. |
| Unit trên binary rebuild chốt `analysis-complete` | 754 | 0 | 1 | Skip probe Photon công khai. |
| WPF đầy đủ | 547 | 1 | 4 | Một render quotation timeout 20 giây; preview opt-in khác skip. |
| WPF kiểm lại các ca liên quan + quotation | 18 | 0 | 0 | Có cả ca quotation từng timeout, nút tham chiếu và render mũi tên. Toàn bộ 548 ca thực chạy của bộ WPF đã có kết quả pass. |
| Architecture | 2 | 0 | 0 | Từ lượt hồi quy cùng đợt, không có đổi layering sau đó. |

AI TRX đầy đủ: `location-cards_net10.0_20261209165825.trx`. WPF/unit kết quả cuối trước bổ sung câu hỏi làm rõ: `analysis-final_net10.0_20261209165040.trx`, `analysis-final_net10.0_20261209165042.trx`. Có một lượt AI trước đó sạch 251 pass; sau bổ sung ba ca (viết tắt, không ứng viên, tác vụ kết hợp), số ca là 254. Không dùng kết quả lượt nhỏ để tuyên bố cả một lượt đầy đủ không từng lỗi môi trường.

### Số gọi đo từ fixture/telemetry

| Ca điển hình | Model logical calls | HTTP tới Gemini | Tool attempts | Routing provider fixture calls | Recovery |
|---|---:|---:|---:|---:|---|
| Ban đầu từ chối sai mã, sau đó Optimize proposal | 3 | 0 | 1 | 1 | 1 lần |
| Ban đầu từ chối sai mã, sau đó Drivers (thiếu căn cứ Kho ở fixture này) | 3 | 0 | 1 | 1 | 1 lần |
| Review scenario hợp lệ | 2 | 0 | 1 | 0 | Không |
| Drivers có Kho xác minh, không ứng viên phù hợp | 2 | 0 | 1 | 3 | Không |
| Optimize + kiểm tài xế | 2 | 0 | 1 | Tùy căn cứ backend | Không |
| Lời chào | 1 | 0 | 0 | 0 | Không |
| Lặp lời báo thành công không có kết quả | 2 | 0 | 0 | 0 | 1 lần rồi dừng |

Số calls lấy từ `StdOut` của các test mới và `AiTurnDetails`; provider là fake IRoutingService, không phải HTTP bản đồ thật. Test sai tool xem nháp có thêm một tool attempt bị chặn bằng `AnalysisTaskMismatch`; không thực thi ghi hay chuẩn bị lại proposal. Mixed batch không bỏ qua analysis vì nháp đang chờ. Các con số không đại diện quota Gemini thật.

Sau lượt đầy đủ còn bổ sung một nhánh nhỏ để câu hỏi làm rõ hợp lệ sau recovery không bị đổi thành lỗi xử lý; kiểm lại: 743 unit pass/1 skip và 17 ca UI hội thoại pass. Lượt 16 ca nguồn/tác vụ sau đó ghi 15 pass/1 lỗi fixture do tên loại xe cố định trùng với dữ liệu test lần trước (`ux_vehicle_types_name`); đã sửa fixture dùng tên/điện thoại riêng, không xóa dữ liệu test hoặc nới constraint.

Đã chốt thêm guard/telemetry/source-basis cho tham số tool sai kiểu: không phát sinh lỗi phụ do gọi GetString/TryGetProperty trên kiểu không phù hợp, task/source chỉ ghi giá trị enum hợp lệ. Không lấy chuỗi do model gửi làm metadata tin cậy. Lượt kiểm ba ca integration ghi 2 pass và fixture còn bị trùng tên do binary cũ; sau buộc rebuild bằng `--no-incremental` sang output `analysis-delivery`, ca fixture đã **pass** (TRX `location-cards_net10.0_20261209171742.trx`), không đổi ràng buộc database. Build sạch 0 warning/0 error; unit trên output rebuild **749 pass, 0 fail, 1 skip** (TRX `analysis-delivery_net10.0_20261209171658.trx`).

Lượt chốt đã kiểm bổ sung malformed arguments xuyên qua source-basis/MCP, không chỉ unit guard. Đồng thời kiểm chứng thiếu căn cứ đánh giá tài xế không biến thành kết luận không ứng viên, và không được quay lại chỉ nhắc nháp sau khi đã có kết quả phân tích. Binary bàn giao kiểm thử ở `.artifacts/analysis-complete/Release/net10.0/` và `net10.0-windows/`; không triển khai hoặc thay tiến trình ứng dụng đang chạy. Runner Build cuối có thêm `--no-incremental` để tránh dùng nhầm binary từ các lượt có output khác nhau. Các bộ có kết quả rõ ràng không được chạy lặp toàn bộ chỉ để tạo một báo cáo xanh mới.

Kết quả cuối trên output rebuild:

- Build: 0 warning, 0 error; log `analysis-complete-build.log`.
- Unit: **754 pass, 0 fail, 1 skip**, TRX `analysis-complete_net10.0_20261209172808.trx`.
- UI hội thoại bị ảnh hưởng: **17 pass, 0 fail, 0 skip**, TRX `analysis-complete_net10.0_20261209172804.trx`.
- Integration kiểm lại các nhánh cuối: **7 pass, 0 fail, 0 skip**, TRX `location-cards_net10.0_20261209172922.trx`: malformed args 2 ca, Review 3 cách diễn đạt, sai tool/mixed batch, không ứng viên trước tạo nháp. Tên xe fixture mới đã có hiệu lực và test lặp được mà không xóa dữ liệu cũ.
- `git diff --check` sạch; index không có file staged. Cluster test được tắt sau kiểm tra.

Các lệnh chốt thêm dùng `-Output analysis-complete`: `Build`, `Test` với filter Unit + AiConversationPresentationTests, và `TestCards` với filter bốn tên nhóm ca phía trên. Toàn bộ 254 ca của lượt AI đầy đủ và hai ca malformed mới đều có kết quả pass trong các lượt được ghi riêng; không tuyên bố đã chạy một lượt đầy đủ 256 ca xanh trên binary cuối. Những khác biệt cuối được kiểm bằng bộ targeted phía trên và unit.

## Chưa nghiệm thu Gemini thật — kịch bản test lại

Không dùng fake tests để khẳng định lựa chọn công cụ của Gemini thật đã ổn định. Chưa được kiểm Gemini thật vì không truy cập key hoặc database đang dùng. Sau khi chạy bản backend/WPF mới trong môi trường được phép:

1. Soạn proposal đủ kg, giờ, liên hệ và vị trí đã xác nhận; giữ thẻ xác nhận nháp đang chờ. Nhắn “bạn tính tuyến tối ưu để tôi kiểm tra thử”, rồi thử “tính phương án tuyến tối ưu để tôi kiểm tra”. Phải có thẻ phương án đúng proposal, không yêu cầu lưu nháp.
2. Nhắn “cho tôi xem lại phương án tuyến đi” và “xem lại tuyến vừa tính”. Với một scenario hợp lệ, nút xem lại trỏ về thẻ đó; không phát thẻ mới hoặc gọi lại provider. Với nhiều scenario, hỏi lại ngắn nếu chưa rõ.
3. Nhắn “có tài xế nào phù hợp không”, “kiểm tra tài xế cho phương án này”, hoặc cách viết tắt tương đương. Kết quả theo đúng giờ/tuyến của scenario; phân biệt không có ứng viên với thiếu giờ/kg/vị trí/ca/căn cứ Kho.
4. Đọc một request được chỉ mã rõ rồi quay về proposal; không trộn nguồn. Chuyển chat gây gián đoạn rồi mở lại; không lấy lịch sử cũ thay nguồn hiện hành.
5. Sửa kg/giờ/địa điểm để làm scenario lỗi thời, thử xem lại; không dùng kết quả cũ như hiện hành. Kiểm thẻ map vẫn một lần và badge xác nhận giữ đúng.
6. Quay lại xác nhận tạo nháp riêng; chỉ một NORMAL/DRAFT được lưu, retry/replay không tạo thêm. Duyệt, hợp đồng, cọc, tạo chuyến và phân công vẫn giữ luồng riêng.
7. Ghi số calls/stop reason của từng lượt trong chi tiết kỹ thuật; không chấp nhận lời nhắc tạo nháp như kết quả phân tích, lời báo đã tính không có thẻ thật, hoặc yêu cầu mã cho proposal.
