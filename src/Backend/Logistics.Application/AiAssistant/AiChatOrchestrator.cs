using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Application.AiAssistant;

public sealed class AiChatOrchestrator(IAiModel model)
{
    public async Task<AiChatResult> RunAsync(string system, JsonArray contents, IAiToolSession session,
        AiAssistantOptions limits, CancellationToken ct, Action<AiInvocation>? record = null, Func<string, Task>? progress = null,
        Guid? turnId = null, Func<AiInvocation, Task>? checkpoint = null,
        Func<string, JsonElement, CancellationToken, Task<string>>? sourceBasis = null,
        Func<string, CancellationToken, Task<string>>? groundAnswer = null, bool draftContinuation = false,
        bool proposalEditing = false, AiAnalysisTurn? analysis = null, AiModelContextState? diagnosticContext = null,
        AiToolContext? toolContext = null)
    {
        var tools = await session.ListAsync(ct);
        if (toolContext is not null)
        {
            tools = tools.Where(t => t.Name switch
            {
                "prepare_request_draft" => !toolContext.ExistingRequest &&
                    (!toolContext.HasProposal || toolContext.PreparedProposal),
                "update_proposal_contacts" or "create_request_draft" =>
                    !toolContext.ExistingRequest && toolContext.PreparedProposal,
                "present_request_result" => toolContext.HasProposal,
                _ => true
            }).ToArray();
        }
        if (draftContinuation)
        {
            tools = tools.Where(t => t.Name is "prepare_request_draft" or "geocode_address" or "validate_request_proposal").ToArray();
            system += "\nAdmin đã chọn khách cho đề xuất. Tiếp tục soạn với khách đã chọn và dữ kiện của tin nhắn trước. " +
                "Nếu đã rõ điểm lấy/giao, có thể chuẩn bị bản xem trước với địa chỉ đã biết và để vị trí cho Admin kiểm tra.";
        }
        var activeTools = tools;
        string? recoveryInstruction = null;
        var invocations = new List<AiInvocation>(); var identity = new AiCallIdentity(); var seen = new HashSet<string>(); var calls = 0;
        var turn = turnId ?? Guid.NewGuid();
        var argumentFailures = new HashSet<(string Tool, AiToolArgumentIssue Issue)>();
        var invalidCalls = new Dictionary<string, AiToolArgumentIssue>();
        string? lastProposalError = null;
        var correctedAnswer = false;
        JsonElement? draftResponseSchema = null;
        long? lookupCustomerId = null;
        var allowRecoveryAnswer = false;
        const string proposalErrorText = "Chưa chuẩn bị được bản xem trước vì dữ liệu kỹ thuật từ AI chưa hợp lệ. Dữ kiện bạn đã cung cấp vẫn còn trong hội thoại; bạn không cần tự nhập hay sửa mã nội bộ.";
        var structuredRepairs = 0;
        var recoveryGeocodes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        async Task Emit(AiInvocation value)
        {
            value = value with { TurnId = turn }; invocations.Add(value); record?.Invoke(value);
            if (checkpoint is not null) { try { await checkpoint(value); } catch { /* Telemetry must not fail business operations. */ } }
        }
        AiChatResult Stop(string reason, string text, string state = "AwaitingInformation") => new(text, invocations, state, reason);
        async Task<bool> RepairAnalysis(int round)
        {
            if (correctedAnswer || round + 1 >= limits.MaxModelCalls || calls >= limits.MaxToolCalls || analysis?.Repair() != true) return false;
            correctedAnswer = true; // Share the existing answer/structured repair budget, not a second retry loop.
            await Emit(new("Recovery", "TransportAnalysis", "Requested", 0, Code: "AnalysisTaskMismatch"));
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = analysis.Correction }) });
            return true;
        }
        for (var round = 0; round < limits.MaxModelCalls; round++)
        {
            ct.ThrowIfCancellationRequested();
            // Validate each response against the exact tools offered for that model call.
            var names = activeTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            if (contents.ToJsonString().Length > limits.MaxContextChars) throw new AiAssistantException("ContextLimit");
            if (progress is not null) await progress("Đang trao đổi với Gemini");
            var timer = Stopwatch.StartNew(); var call = Guid.NewGuid(); var started = DateTimeOffset.UtcNow;
            await Emit(new("ModelStart", limits.Model, "Started", 0, CallId: call, CallOrdinal: round + 1, StartedAt: started,
                InputChars: contents.ToJsonString().Length));
            AiModelReply reply;
            try
            {
                reply = await model.GenerateObservedAsync(system + recoveryInstruction, contents, draftResponseSchema.HasValue ? [] : activeTools,
                    new(turn, call, round + 1, Emit, draftResponseSchema,
                        draftResponseSchema.HasValue ? "StructuredDraftRecovery" : correctedAnswer ? "Correction" : "Initial", diagnosticContext), ct);
                ct.ThrowIfCancellationRequested();
                await Emit(new("Model", limits.Model, "Completed", timer.ElapsedMilliseconds, reply.InputTokens, reply.OutputTokens,
                    CallId: call, CallOrdinal: round + 1, StartedAt: started));
            }
            catch (Exception error)
            {
                var code = error is AiAssistantException ai ? ai.Code : error is OperationCanceledException
                    ? (ct.IsCancellationRequested ? "Cancelled" : "Timeout") : error is HttpRequestException ? "Network" : "AssistantUnavailable";
                await Emit(new("Model", limits.Model, "Failed", timer.ElapsedMilliseconds, CallId: call, CallOrdinal: round + 1,
                    StartedAt: started, Code: code));
                // A malformed candidate executes no tools, even after earlier rounds geocoded
                // stops successfully. Switch to JSON once, within the existing call budgets.
                var lookupRecovery = !draftContinuation && !proposalEditing && analysis?.Task is null && analysis?.Attempted != true &&
                    toolContext is { SelectedCustomer: false, PreparedProposal: false, HasProposal: false, ExistingRequest: false } &&
                    lookupCustomerId.HasValue && invocations.Any(i => i.Kind == "Tool" && i.Name == "geocode_address" && i.Outcome == "Completed");
                if (!correctedAnswer && (draftContinuation || proposalEditing || lookupRecovery) && analysis?.Expected != true && !draftResponseSchema.HasValue && round + 1 < limits.MaxModelCalls &&
                    calls < limits.MaxToolCalls && code == "IncompleteModelOutput" &&
                    names.Contains("prepare_request_draft") && invocations.Any(i => i.Kind == "Http" && i.CallId == call &&
                        i.ProviderResponse?.FinishReason == "MALFORMED_FUNCTION_CALL"))
                {
                    correctedAnswer = true;
                    allowRecoveryAnswer = lookupRecovery;
                    draftResponseSchema = DraftResponseSchema(tools.Single(t => t.Name == "prepare_request_draft").Schema,
                        lookupRecovery ? lookupCustomerId : null);
                    system += lookupRecovery
                        ? "\nPhản hồi gọi công cụ vừa lỗi; chưa có đề xuất hay thẻ bản đồ. Chỉ trả một thuộc tính JSON, không gọi công cụ. " +
                            "Nếu Admin đang soạn yêu cầu, trả payload từ toàn bộ dữ kiện đã trao đổi, dùng đúng customerId của kết quả tra cứu duy nhất. " +
                            "Tra cứu không phải đã chọn khách: backend vẫn yêu cầu Admin chọn khách trước khi tiếp tục. " +
                            "Nếu chỉ tra cứu/giải thích, trả answer, không tạo payload. Nếu thiếu hoặc mơ hồ dữ kiện, trả question là câu hỏi ngắn. " +
                            "Không hướng dẫn chọn vị trí hay bấm thẻ chưa có. Điểm/lô mới dùng clientKey ngắn; giữ mọi điểm, lô, liên hệ và thời gian đã biết. " +
                            "Bỏ dữ kiện chưa biết, không bịa tọa độ hoặc bên bốc/dỡ; backend tái dùng geocode đã có và cấp UUID."
                        : "\nTrong lượt này chỉ trích xuất dữ kiện, không gọi công cụ. " +
                        "Trả đúng một thuộc tính JSON: payload để điền bản xem trước từ khách đã chọn và dữ kiện chắc chắn, " +
                        "hoặc question để hỏi đúng một dữ kiện cơ bản còn thiếu. Bỏ trường chưa biết, nhất là tọa độ hoặc liên hệ. " +
                        "Giữ mọi điểm và lô đã rõ. Điểm/lô mới dùng clientKey ngắn như lay_1, giao_1, lo_1; backend cấp UUID. " +
                        "Khi sửa, sao nguyên clientKey backend đã trả. Liên kết lô đúng tham chiếu của điểm. Không báo đã thực hiện thao tác.";
                    if (proposalEditing)
                        system += "\nĐang chỉnh đề xuất Prepared hiện hành. Trả đủ payload hiện hành và chỉ thay dữ kiện Admin vừa cung cấp. " +
                            "Giữ nguyên khách, clientKey, mọi điểm/lô, địa chỉ, tọa độ và liên kết còn lại. Không đưa token xác nhận vào payload. " +
                            "Không rõ Admin nói lô nào thì trả question để hỏi, không đoán. Không tự tạo yêu cầu hay xác nhận thay Admin.";
                    continue;
                }
                // A malformed candidate has executed no tool. One repair also covers
                // the initial customer lookup, before a selected customer exists.
                if (!correctedAnswer && !draftResponseSchema.HasValue && round + 1 < limits.MaxModelCalls && calls < limits.MaxToolCalls &&
                    code == "IncompleteModelOutput" && invocations.Any(i => i.Kind == "Http" && i.CallId == call &&
                        i.ProviderResponse?.FinishReason == "MALFORMED_FUNCTION_CALL"))
                {
                    correctedAnswer = true;
                    await Emit(new("Recovery", "MalformedFunctionCall", "Requested", 0, Code: "IncompleteModelOutput"));
                    system += "\nPhản hồi vừa rồi có function call không hợp lệ, chưa thực thi công cụ nào từ phản hồi đó. " +
                        "Sửa một lần theo schema công cụ. Dùng dữ kiện đã có trong context; chưa rõ thì hỏi ngắn. Không lặp thao tác đã có kết quả backend.";
                    if (!draftContinuation && !proposalEditing && analysis?.Expected != true &&
                        toolContext is { SelectedCustomer: false, PreparedProposal: false, HasProposal: false, ExistingRequest: false })
                    {
                        // An empty context does not establish draft intent. Keep lookup and
                        // analysis available while avoiding both large proposal grammars once.
                        activeTools = tools.Where(t => t.Name is "search_customers" or "get_request_context" or
                            "geocode_address" or "analyze_transport" or "preview_transport_plan" or "preview_handling_price").ToArray();
                        recoveryInstruction = "\nTrong lượt sửa này dùng nhóm công cụ nhẹ để làm rõ bước tiếp theo theo đúng ý định hiện hành. " +
                            "Chỉ khi Admin đang soạn yêu cầu mới và cần chọn khách, gọi search_customers với purpose SelectForDraft từ tên/mã đã cung cấp. " +
                            "Nếu chỉ tra cứu khách, giữ purpose Lookup hoặc ClarifyLookup, không chuyển sang soạn. " +
                            "Nếu đang phân tích hồ sơ, giữ tác vụ và mã yêu cầu đã được chỉ rõ. " +
                            "Thiếu tên/mã hoặc chưa rõ mục tiêu thì hỏi ngắn, không bịa query, không tự chọn khách. Giữ toàn bộ dữ kiện điểm/lô và thời gian đã biết.";
                    }
                    continue;
                }
                throw;
            }
            var content = reply.Content;
            if (content["parts"] is not JsonArray parts || parts.Count == 0) throw new AiAssistantException("InvalidModelOutput");
            var functions = parts.OfType<JsonObject>().Where(p => p["functionCall"] is not null).ToArray();
            Dictionary<string, JsonObject[]>? recoveryStops = null;
            if (draftResponseSchema.HasValue)
            {
                if (functions.Length != 0) throw new AiAssistantException("InvalidModelOutput");
                var data = ReadDraftResponse(ModelText(parts), allowRecoveryAnswer);
                if ((data.Question ?? data.Answer) is { } responseText)
                {
                    // Structured prose has the same grounding checks as ordinary prose.
                    parts = new JsonArray(new JsonObject { ["text"] = responseText });
                }
                else
                {
                    if (allowRecoveryAnswer && (data.Arguments!["payload"] is not JsonObject payload ||
                        payload["customerId"] is not JsonValue customer || !customer.TryGetValue<long>(out var id) || id != lookupCustomerId))
                        throw new AiAssistantException("InvalidModelOutput");
                    // Backend tool calls remain local; lookup does not select the customer.
                    // Editing known cargo data never triggers fresh geocoding as a side effect.
                    recoveryStops = !proposalEditing && names.Contains("geocode_address") ? DraftStopsToGeocode(data.Arguments!) : [];
                    foreach (var (address, stops) in recoveryStops)
                        if (recoveryGeocodes.TryGetValue(address, out var cached)) ApplyGeocodeSuggestion(address, stops, cached);
                    functions = [.. recoveryStops.Keys.Where(address => !recoveryGeocodes.ContainsKey(address)).Take(limits.MaxToolCalls - calls - 1)
                        .Select(address => LocalCall("geocode_address", new JsonObject { ["address"] = address })),
                        LocalCall("prepare_request_draft", data.Arguments!)];
                }
            }
            if (functions.Length == 0)
            {
                var answer = ModelText(parts);
                if (string.IsNullOrWhiteSpace(answer) || answer.Length > 16000) throw new AiAssistantException("InvalidModelOutput");
                if (analysis?.RejectText(answer) == true)
                {
                    if (await RepairAnalysis(round)) continue;
                    return Stop("AnalysisTaskMismatch", AiAnalysisTurn.Failure);
                }
                var grounded = groundAnswer is null ? answer : await groundAnswer(answer, ct);
                if (grounded == answer) return new(answer, invocations);
                if (correctedAnswer || round + 1 >= limits.MaxModelCalls)
                    return Stop("UnverifiedProposalReply", grounded);

                // Give this turn one chance to call prepare or ask a concrete question. Never publish
                // the unsupported statement or add it to the history as an actual outcome.
                correctedAnswer = true;
                system += "\nCâu trả lời vừa thử viện dẫn kết quả hoặc thẻ mà backend chưa xác nhận. " +
                    "Dùng present_request_result với tham chiếu hiện hành nếu Admin đang hỏi kết quả đã có. " +
                    "Nếu cần bản xem trước mới, gọi prepare_request_draft khi đủ dữ kiện hoặc hỏi đúng dữ kiện còn thiếu. " +
                    "Không hướng dẫn sử dụng thẻ khi chưa có thẻ phù hợp.";
                continue;
            }
            if (!draftResponseSchema.HasValue) contents.Add(content.DeepClone());
            var results = new JsonArray();
            var analysisMismatch = false;
            for (var index = 0; index < functions.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (functions[index]["functionCall"] is not JsonObject function || function["name"] is not JsonValue nameValue ||
                    !nameValue.TryGetValue<string>(out var requested)) throw new AiAssistantException("InvalidModelOutput");
                var name = names.Contains(requested) ? requested : "UnknownTool";
                var args = JsonSerializer.SerializeToElement(function["args"] ?? new JsonObject());
                var basis = sourceBasis is null ? "standalone" : await sourceBasis(name, args, ct);
                var canonicalArgs = args;
                if (name == "search_customers" && function["args"] is JsonObject searchArgs)
                {
                    var normalized = searchArgs.DeepClone().AsObject();
                    if (normalized["query"] is JsonValue query && query.TryGetValue<string>(out var term)) normalized["query"] = term.Trim();
                    if (!normalized.ContainsKey("page")) normalized["page"] = 1;
                    if (!normalized.ContainsKey("purpose")) normalized["purpose"] = "Lookup";
                    canonicalArgs = JsonSerializer.SerializeToElement(normalized);
                }
                if ((name is "get_request_context" or "preview_transport_plan") && function["args"] is JsonObject requestArgs &&
                    requestArgs["requestCode"] is JsonValue codeValue && codeValue.TryGetValue<string>(out var requestCode))
                {
                    var normalized = requestArgs.DeepClone().AsObject();
                    normalized["requestCode"] = requestCode.Trim().ToUpperInvariant();
                    canonicalArgs = JsonSerializer.SerializeToElement(normalized);
                }
                var fingerprint = identity.Arguments(canonicalArgs); var source = identity.Fingerprint(basis);
                var callBasis = name + ":" + fingerprint + ":" + source;
                if (!seen.Add(callBasis))
                {
                    var issue = invalidCalls.GetValueOrDefault(callBasis);
                    await Emit(new("ToolSkipped", name, "Skipped", 0, CallId: call, CallOrdinal: round + 1,
                        Code: "NoProgress", Fingerprint: fingerprint, SourceFingerprint: source, ArgumentIssue: issue));
                    if (analysis?.Expected == true && !analysis.HasResult) return Stop("AnalysisTaskMismatch", AiAnalysisTurn.Failure);
                    return Stop("NoProgress", issue is not null && IsProposalTool(name) ? proposalErrorText :
                        "Chưa có dữ kiện mới để thực hiện tiếp. Bạn bổ sung thông tin hoặc điều chỉnh mục tiêu trao đổi nhé.");
                }
                if (++calls > limits.MaxToolCalls) throw new AiAssistantException("ToolLimit");
                timer.Restart();
                if (progress is not null) await progress(name switch
                {
                    "preview_transport_plan" => "Đang tính phương án", "prepare_request_draft" => "Đang chuẩn bị đề xuất",
                    "validate_request_proposal" => "Đang kiểm tra đề xuất", "search_customers" => "Đang tra cứu khách hàng", _ => "Đang đọc dữ liệu"
                });
                JsonElement output;
                await Emit(new("ToolStart", name, "Started", 0, CallId: call, CallOrdinal: round + 1,
                    ToolOrdinal: calls, StartedAt: DateTimeOffset.UtcNow, Fingerprint: fingerprint, SourceFingerprint: source));
                try
                {
                    if (analysis?.WrongDraftTool(name) == true || analysis?.WrongAnalysisTool(name, args) == true)
                        output = JsonSerializer.SerializeToElement(new { error = "AnalysisTaskMismatch", guidance = analysis.Correction });
                    else if (name == "UnknownTool") output = JsonSerializer.SerializeToElement(new { error = "UnknownTool" });
                    else if (function["args"] is not JsonObject) output = JsonSerializer.SerializeToElement(new
                    {
                        error = "InvalidArguments",
                        argumentIssue = new { path = "$", expected = "Đối tượng JSON.", kind = "Type" }
                    });
                    else output = await session.CallAsync(name, args, ct);
                }
                catch (Exception failure)
                {
                    await Emit(new("Tool", name, "Failed", timer.ElapsedMilliseconds, CallId: call, CallOrdinal: round + 1,
                        ToolOrdinal: calls, Code: failure is OperationCanceledException ? "Cancelled" : "ToolFailed",
                        Fingerprint: fingerprint, SourceFingerprint: source)); throw;
                }
                var size = output.GetRawText().Length;
                var outputBytes = System.Text.Encoding.UTF8.GetByteCount(output.GetRawText());
                if (size > limits.MaxToolOutputChars) output = JsonSerializer.SerializeToElement(new { error = "ToolOutputLimit" });
                var code = output.TryGetProperty("error", out var errorCode) ? errorCode.GetString() : null;
                if (name == "search_customers") lookupCustomerId = ReadLookupCustomer(args, output, code);
                analysisMismatch |= code == "AnalysisTaskMismatch";
                analysis?.Observe(name, args, output);
                if (name is "analyze_transport" or "preview_transport_plan")
                    await Emit(new("Analysis", analysis?.Task ?? "Calculate", code is null ? "BackendResult" : "NeedsResolution", 0,
                        Code: code, Source: args.ValueKind == JsonValueKind.Object && args.TryGetProperty("source", out var selectedSource)
                            && selectedSource.ValueKind == JsonValueKind.String && selectedSource.GetString() is "Proposal" or "Request"
                            ? selectedSource.GetString() : "Context",
                        SourceFingerprint: source, CallId: call, CallOrdinal: round + 1));
                var planAction = code is null && output.TryGetProperty("planAction", out var verifiedPlan)
                    ? verifiedPlan.Deserialize<AiVerifiedPlanAction>(JsonSerializerOptions.Web) : null;
                var issueDetail = ReadArgumentIssue(output, code);
                var assessment = name is "preview_transport_plan" or "analyze_transport" && output.TryGetProperty("assessment", out var planning) &&
                    planning.ValueKind == JsonValueKind.Object ? planning : default;
                var readOnlyReview = name == "analyze_transport" && code is null && args.ValueKind == JsonValueKind.Object &&
                    args.TryGetProperty("action", out var readAction) && readAction.ValueKind == JsonValueKind.String && readAction.GetString() == "Review";
                int? Count(string property) => readOnlyReview ? 0 : assessment.ValueKind == JsonValueKind.Object &&
                    assessment.TryGetProperty(property, out var value) && value.TryGetInt32(out var count) ? count : null;
                var draftAction = code is null && (name is "prepare_request_draft" or "update_proposal_contacts" or "present_request_result") &&
                    output.TryGetProperty("draftAction", out var verified) && verified.ValueKind == JsonValueKind.Object
                    ? verified.Deserialize<AiVerifiedDraftAction>(JsonSerializerOptions.Web) : null;
                var analysisInBatch = functions.Skip(index + 1).Any(f => f["functionCall"]?["name"]?.GetValue<string>() is "analyze_transport" or "preview_transport_plan");
                if (analysisInBatch && draftAction?.State == "AwaitingConfirmation") draftAction = null;
                await Emit(new("Tool", name, code is null ? "Completed" : "Failed", timer.ElapsedMilliseconds,
                    CallId: call, CallOrdinal: round + 1, ToolOrdinal: calls, StartedAt: DateTimeOffset.UtcNow - timer.Elapsed,
                    Code: code, InputChars: args.GetRawText().Length, OutputBytes: outputBytes,
                    Fingerprint: fingerprint, SourceFingerprint: source, ArgumentIssue: issueDetail, DraftAction: draftAction is null ? null : draftAction with { Receipt = null },
                    RoutingCalls: Count("routingCalls"), MatrixCalls: Count("matrixCalls"), PlanAction: planAction));
                if (name == "geocode_address" && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("address", out var geocodeAddress) &&
                    geocodeAddress.ValueKind == JsonValueKind.String && code != "InvalidArguments")
                    recoveryGeocodes[geocodeAddress.GetString()!.Trim()] = output;
                if (recoveryStops is not null && name == "geocode_address")
                {
                    var address = args.GetProperty("address").GetString()!;
                    if (code is null) ApplyGeocodeSuggestion(address, recoveryStops[address], output);
                    continue;
                }
                if (IsProposalTool(name))
                {
                    lastProposalError = code;
                    if (issueDetail is not null)
                    {
                        invalidCalls[callBasis] = issueDetail;
                        if (!argumentFailures.Add((name, issueDetail))) return Stop("NoProgress", proposalErrorText);
                    }
                    if (code == "ProposalPersistenceFailed") return Stop("ProposalPersistenceFailed",
                        "Chưa xác định được kết quả lưu đề xuất. Hãy đọc lại hội thoại trước khi thao tác tiếp.");
                    if (code is null) argumentFailures.RemoveWhere(failure => failure.Tool == name);
                }
                string? state = output.TryGetProperty("interaction", out var control) && control.ValueKind == JsonValueKind.Object
                    && control.TryGetProperty("state", out var stateValue) ? stateValue.GetString() : null;
                var continueAnalysis = (analysis?.Expected == true || analysisInBatch) && state == "AwaitingConfirmation";
                if (!continueAnalysis && (state is "AwaitingCustomer" or "AwaitingLocation" or "AwaitingConfirmation" or "NeedsInformation" ||
                    draftAction is not null && (name == "present_request_result" || draftResponseSchema.HasValue && name == "prepare_request_draft"))
                    )
                {
                    // This turn ends; never submit unmatched IDs to the provider or fabricate responses.
                    var recordedUntil = Math.Min(functions.Length, index + 1 + limits.MaxToolCalls);
                    for (var remaining = index + 1; remaining < recordedUntil; remaining++)
                    {
                        var pendingName = functions[remaining]["functionCall"] is JsonObject pending && pending["name"] is JsonValue pendingValue &&
                            pendingValue.TryGetValue<string>(out var textName) ? textName : null;
                        await Emit(new("ToolSkipped", pendingName is not null && names.Contains(pendingName) ? pendingName : "UnknownTool",
                            "Skipped", 0, CallId: call, CallOrdinal: round + 1, Code: state));
                    }
                    if (recordedUntil < functions.Length) await Emit(new("BatchSkipped", "Mcp", "Skipped", 0,
                        CallId: call, CallOrdinal: round + 1, Code: state, SkippedCount: functions.Length - recordedUntil));
                    if (draftAction is not null)
                    {
                        var question = state == "NeedsInformation" && control.TryGetProperty("question", out var prompt) ? prompt.GetString() : null;
                        return Stop(draftAction.State, question ?? "", draftAction.State is "Receipt" or "NeedsInformation" ? "Completed" : draftAction.State);
                    }
                    var lead = state switch
                    {
                        "AwaitingCustomer" => control.TryGetProperty("purpose", out var purpose) && purpose.GetString() == "Lookup"
                            ? "Bạn chọn khách cần tra cứu trên thẻ." : "Bạn chọn khách cho đề xuất trên thẻ.",
                        "AwaitingLocation" => "Bạn xác nhận vị trí tại các thẻ bản đồ. Đề xuất chưa tạo yêu cầu.",
                        _ => "Bạn xem nội dung trên thẻ và xác nhận riêng nếu muốn tạo bản nháp."
                    };
                    return Stop(state!, lead, state!);
                }
                if (code == "ToolOutputLimit") throw new AiAssistantException(code);
                if (draftResponseSchema.HasValue)
                {
                    if (name == "prepare_request_draft" && code == "InvalidArguments" && issueDetail is not null &&
                        structuredRepairs == 0 && round + 1 < limits.MaxModelCalls && calls < limits.MaxToolCalls)
                    {
                        structuredRepairs++;
                        system += "\nDữ liệu JSON vừa trả chưa hợp lệ tại " + issueDetail.Path + ": " + issueDetail.Expected +
                            " Sửa đúng lỗi kỹ thuật này một lần, giữ nguyên khách và mọi dữ kiện đã biết. Không hỏi Admin về mã nội bộ.";
                        // Retry extraction with the previous payload as data, never as an executed tool call.
                        contents.Add(new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(
                            new JsonObject { ["text"] = new JsonObject { ["payload"] = function["args"]!["payload"]!.DeepClone() }.ToJsonString() }) });
                        break;
                    }
                    return Stop(code ?? "DraftCardUnavailable", code == "InvalidArguments" ? proposalErrorText :
                        "Đã giữ khách bạn chọn. Có lỗi kỹ thuật khi chuẩn bị bản xem trước; chưa có kết quả hoàn tất. Dữ kiện đã cung cấp vẫn còn trong hội thoại.");
                }
                var response = new JsonObject { ["name"] = requested, ["response"] = JsonNode.Parse(output.GetRawText()) };
                if (function["id"] is { } id) response["id"] = id.DeepClone();
                results.Add(new JsonObject { ["functionResponse"] = response });
            }
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = results });
            // Restore only after validating/executing the recovery batch and pairing its
            // responses. Human-choice branches above still end the turn as before.
            activeTools = tools;
            recoveryInstruction = null;
            if (analysisMismatch && analysis?.RequestedTaskCompleted != true || analysis?.Expected == true && !analysis.HasResult && !analysis.Attempted)
            {
                if (!await RepairAnalysis(round)) return Stop("AnalysisTaskMismatch", AiAnalysisTurn.Failure);
            }
        }
        if (lastProposalError == "InvalidArguments") return Stop("InvalidArguments", proposalErrorText);
        throw new AiAssistantException("ModelCallLimit");
    }

    private static JsonObject LocalCall(string name, JsonObject arguments) =>
        new() { ["functionCall"] = new JsonObject { ["name"] = name, ["args"] = arguments } };

    private static Dictionary<string, JsonObject[]> DraftStopsToGeocode(JsonObject arguments)
    {
        if (arguments["payload"] is not JsonObject payload || payload["stops"] is not JsonArray stops) return [];
        return stops.OfType<JsonObject>().Where(stop => stop["latitude"] is null && stop["longitude"] is null &&
                stop["address"] is JsonValue text && text.TryGetValue<string>(out var address) && address?.Trim().Length is >= 5 and <= 300)
            .GroupBy(stop => stop["address"]!.GetValue<string>().Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    }

    private static void ApplyGeocodeSuggestion(string address, IEnumerable<JsonObject> stops, JsonElement result)
    {
        if (!result.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array) return;
        var words = address.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        bool Matches(string label) => words.All(word => label.Contains(word, StringComparison.OrdinalIgnoreCase));
        (string Name, decimal Latitude, decimal Longitude)? suggestion = null;
        var ambiguous = false;
        foreach (var candidate in candidates.EnumerateArray())
        {
            if (candidate.ValueKind != JsonValueKind.Object ||
                !candidate.TryGetProperty("displayName", out var label) || label.ValueKind != JsonValueKind.String ||
                label.GetString() is not { Length: > 0 } name ||
                !Matches(name) ||
                !candidate.TryGetProperty("coordinate", out var point) || point.ValueKind != JsonValueKind.Object ||
                !point.TryGetProperty("latitude", out var lat) || lat.ValueKind != JsonValueKind.Number ||
                !point.TryGetProperty("longitude", out var lng) || lng.ValueKind != JsonValueKind.Number ||
                !lat.TryGetDecimal(out var latitude) || latitude is < -90 or > 90 ||
                !lng.TryGetDecimal(out var longitude) || longitude is < -180 or > 180) continue;
            var comma = name.IndexOf(',');
            if (Matches(comma < 0 ? name : name[..comma]))
            {
                suggestion = (name, latitude, longitude);
                ambiguous = false;
                break; // Prefer a place-name match over a match in city/district text.
            }
            ambiguous |= suggestion.HasValue;
            suggestion = (name, latitude, longitude);
        }
        if (ambiguous || suggestion is not { } pin) return;
        foreach (var stop in stops)
        {
            stop["address"] = pin.Name;
            stop["latitude"] = pin.Latitude;
            stop["longitude"] = pin.Longitude;
        }
    }

    // Provider text parts are contiguous fragments, not paragraph boundaries. Preserve their whitespace verbatim.
    private static string ModelText(JsonArray parts) => string.Concat(parts.OfType<JsonObject>()
        .Where(p => p["thought"]?.GetValue<bool>() != true)
        .Select(p => p["text"]?.GetValue<string>()));

    private static long? ReadLookupCustomer(JsonElement args, JsonElement output, string? error)
    {
        if (error is not null) return null;
        var purpose = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("purpose", out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : null : "Lookup";
        if (purpose is not ("Lookup" or "ClarifyLookup") ||
            !output.TryGetProperty("hasMore", out var more) || more.ValueKind != JsonValueKind.False ||
            !output.TryGetProperty("customers", out var customers) || customers.ValueKind != JsonValueKind.Array || customers.GetArrayLength() != 1)
            return null;
        var customer = customers[0];
        return customer.ValueKind == JsonValueKind.Object && customer.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var customerId) &&
            customerId > 0 && customer.TryGetProperty("eligible", out var eligible) && eligible.ValueKind == JsonValueKind.True ? customerId : null;
    }

    private static JsonElement DraftResponseSchema(JsonElement prepareSchema, long? lookupCustomer = null)
    {
        var schema = JsonNode.Parse(prepareSchema.GetRawText())!.AsObject();
        schema.Remove("required");
        schema["properties"]!["question"] = new JsonObject { ["type"] = "string" };
        if (lookupCustomer is { } id)
        {
            schema["properties"]!["answer"] = new JsonObject { ["type"] = "string" };
            var payload = schema["properties"]!["payload"]!.AsObject();
            payload["required"] = new JsonArray(JsonValue.Create("customerId"));
            payload["properties"]!["customerId"]!["enum"] = new JsonArray(JsonValue.Create(id));
        }
        SimplifyResponseGrammar(schema);
        return JsonSerializer.SerializeToElement(schema);
    }

    private static void SimplifyResponseGrammar(JsonObject schema)
    {
        // Array bounds expand Gemini's decoding grammar. MCP still checks the original schema,
        // including bounds and UUID/date formats, before the payload can reach the handler.
        schema.Remove("maxItems");
        schema.Remove("format");
        if (schema["properties"] is JsonObject properties)
            foreach (var property in properties)
                SimplifyResponseGrammar(property.Value!.AsObject());
        if (schema["items"] is JsonObject items) SimplifyResponseGrammar(items);
    }

    private static (JsonObject? Arguments, string? Question, string? Answer) ReadDraftResponse(string text, bool allowAnswer)
    {
        if (text.Length is < 2 or > 30000) throw new AiAssistantException("InvalidModelOutput");
        try
        {
            using var response = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            if (response.RootElement.ValueKind == JsonValueKind.Object)
            {
                var fields = response.RootElement.EnumerateObject().ToArray();
                if (fields.Length == 1 && fields[0].NameEquals("payload") && fields[0].Value.ValueKind == JsonValueKind.Object)
                    return (JsonNode.Parse(text)!.AsObject(), null, null);
                if (fields.Length == 1 && fields[0].NameEquals("question") && fields[0].Value.ValueKind == JsonValueKind.String &&
                    fields[0].Value.GetString()?.Trim() is { Length: > 1 and <= 500 } question && question.EndsWith('?'))
                    return (null, question, null);
                if (allowAnswer && fields.Length == 1 && fields[0].NameEquals("answer") && fields[0].Value.ValueKind == JsonValueKind.String &&
                    fields[0].Value.GetString()?.Trim() is { Length: > 0 and <= 16000 } answer)
                    return (null, null, answer);
            }
        }
        catch (JsonException) { throw new AiAssistantException("InvalidModelOutput"); }
        throw new AiAssistantException("InvalidModelOutput");
    }

    private static bool IsProposalTool(string name) => name is "prepare_request_draft" or "update_proposal_contacts" or "validate_request_proposal";

    private static AiToolArgumentIssue? ReadArgumentIssue(JsonElement response, string? code)
    {
        if (code != "InvalidArguments" || !response.TryGetProperty("argumentIssue", out var issue) ||
            issue.ValueKind != JsonValueKind.Object) return null;
        return issue.TryGetProperty("path", out var path) && issue.TryGetProperty("expected", out var expected) &&
            issue.TryGetProperty("kind", out var kind) && path.GetString() is { Length: <= 200 } safePath &&
            expected.GetString() is { Length: <= 300 } safeExpected && kind.GetString() is { Length: <= 40 } safeKind
            ? new(safePath, safeExpected, safeKind) : null;
    }
}
