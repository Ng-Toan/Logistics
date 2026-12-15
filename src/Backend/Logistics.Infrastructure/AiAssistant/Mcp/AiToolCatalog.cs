using System.Text.Json;
using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;
using System.Text.RegularExpressions;

namespace Logistics.Infrastructure.AiAssistant.Mcp;

internal static class AiToolCatalog
{
    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static readonly JsonElement Request = Schema("""{"type":"object","properties":{"requestCode":{"type":"string","minLength":1,"maxLength":100}},"additionalProperties":false}""");
    private static readonly JsonElement Proposal = AiProposalToolInput.Schema;
    public static readonly IReadOnlyList<AiToolDefinition> Definitions =
    [
        new("analyze_transport", "Phân tích chỉ đọc, không cần tạo nháp để có mã. Chọn nguồn Proposal khi nói nội dung đang soạn; Request chỉ khi Admin chỉ rõ mã hoặc chat gắn hồ sơ. Calculate tính tuyến; Optimize tối ưu thứ tự; Drivers kiểm tài xế bằng evaluator chung, dùng scenarioId nếu nói phương án đã có; Review đọc lại phương án còn hiệu lực, không tính/geocode lại, không tạo thẻ trùng. Nhiều phương án chưa rõ thì hỏi/chọn scenarioId. Thiếu dữ kiện trả đúng phần thiếu, không yêu cầu tạo nháp/hợp đồng/cọc cho phân tích.",
            Schema("""{"type":"object","properties":{"action":{"type":"string","enum":["Calculate","Optimize","Review","Drivers"]},"source":{"type":"string","enum":["Proposal","Request"]},"requestCode":{"type":"string","minLength":1,"maxLength":100},"scenarioId":{"type":"string","format":"uuid"},"checkDrivers":{"type":"boolean","description":"Kết hợp với Calculate/Optimize khi Admin muốn tính/tối ưu và kiểm tài xế trong cùng lượt. Review chỉ đọc, không dùng cờ này. Optimize có thể dùng scenarioId làm cơ sở so sánh; giữ giờ/thứ tự của phương án đó và thực sự tối ưu lại."}},"required":["action","source"],"additionalProperties":false}""")),
        new("search_customers", "Tra cứu khách theo mã/tên, tối đa 10/trang. purpose Lookup (mặc định) chỉ đọc; ClarifyLookup phát lựa chọn làm rõ khách đang xem; SelectForDraft để chọn khách khi soạn; ChangeDraftCustomer khi Admin yêu cầu đổi khách. Không tự đổi khách đề xuất.",
            Schema("""{"type":"object","properties":{"query":{"type":"string","minLength":2,"maxLength":100},"page":{"type":"integer","minimum":1,"maximum":100},"purpose":{"type":"string","enum":["Lookup","ClarifyLookup","SelectForDraft","ChangeDraftCustomer"]}},"required":["query"],"additionalProperties":false}""")),
        new("preview_handling_price", "Tính phí Bốc/dỡ chỉ đọc bằng calculator backend dùng chung. source Proposal dùng đề xuất đang soạn; Request dùng đúng mã hoặc hồ sơ gắn hội thoại. Không tự tính tiền trong model. Kết quả dự kiến, chưa phải báo giá/receipt và không ghi dữ liệu.",
            Schema("""{"type":"object","properties":{"source":{"type":"string","enum":["Proposal","Request"]},"requestCode":{"type":"string","minLength":1,"maxLength":100}},"required":["source"],"additionalProperties":false}""")),
        new("get_request_context", "Đọc yêu cầu theo mã đầy đủ. Bỏ requestCode chỉ khi hội thoại đã gắn một yêu cầu. Không nhận ID hay phiên bản do model cung cấp.", Request),
        new("validate_request_proposal", "Kiểm payload đề xuất theo validator nghiệp vụ, không lưu yêu cầu.", Proposal),
        new("preview_transport_plan", "Tính theo requestCode, hồ sơ gắn hội thoại hoặc đề xuất hiện hành. Truyền đúng mã đầy đủ để mở phương án mới cho hồ sơ trong chat chung. Khi dùng scenarioId, mã hồ sơ có thể kế thừa từ thẻ. Bỏ giờ thử giữ mốc của phương án tham chiếu nếu có scenarioId, hoặc mốc gốc của hồ sơ; không nhận null. Giờ thử phải ISO 8601 đầy đủ có Z/offset, hỏi Admin khi mơ hồ. Kết quả gồm baseline, giờ gốc/giờ thử và so với giờ khách gốc. areaOnly chỉ kiểm vùng, không tính tuyến. suggestOrder đề xuất thứ tự điểm hợp lệ. checkDrivers đánh giá ứng viên tại thời điểm kiểm tra theo giờ và thứ tự của phương án này. Khi Admin muốn giữ tuyến này để thử giờ hoặc kiểm tài xế, truyền scenarioId của phương án còn hiệu lực. Kết hợp với startAt, desiredDeliveryAt và/hoặc checkDrivers=true; Chỉ thêm suggestOrder=true nếu Admin yêu cầu tối ưu lại phương án tham chiếu; không kết hợp areaOnly hay useOriginal. Nếu chưa rõ phương án nào, hỏi Admin. Khi chỉ kiểm giờ và thứ tự gốc, truyền useOriginal=true. Không giữ chỗ hay phân công.",
            Schema("""{"type":"object","properties":{"requestCode":{"type":"string","minLength":1,"maxLength":100},"startAt":{"type":"string","format":"date-time","description":"Giờ bắt đầu thực hiện giả định, ví dụ 2026-12-25T09:00:00+07:00; bỏ trường để giữ giờ bắt đầu có hiệu lực của phương án tham chiếu hoặc mốc gốc."},"desiredDeliveryAt":{"type":"string","format":"date-time","description":"Giờ giao mong muốn giả định khi Admin yêu cầu thử; bỏ trường để giữ giờ giao có hiệu lực; không thay mốc khách yêu cầu gốc."},"areaOnly":{"type":"boolean"},"suggestOrder":{"type":"boolean"},"checkDrivers":{"type":"boolean"},"scenarioId":{"type":"string","format":"uuid","description":"ID từ thẻ phương án cùng nguồn còn hiệu lực; giữ tuyến và kế thừa giờ không được ghi đè."},"useOriginal":{"type":"boolean"}},"additionalProperties":false}""")),
        new("prepare_request_draft", "Chuẩn bị bản xem trước bằng payload. Điểm/lô mới dùng clientKey tham chiếu ngắn như lay_1, giao_1, lo_1; backend cấp UUID. Khi sửa, sao nguyên clientKey backend đã trả và giữ mọi dòng. Mỗi điểm có handlingProvider CUSTOMER (khách tự bố trí) hoặc COMPANY (thuê công ty). Không mặc định; hỏi gộp các điểm thiếu. Câu khách tự bốc ở A, công ty dỡ ở B phải gắn đúng điểm. Không tự tính tiền. Bỏ dữ kiện chưa biết, kể cả kg. Dùng số JSON, giờ ISO 8601 có múi giờ, PICKUP/DELIVERY và liên kết đúng tham chiếu điểm. Chỉ xác nhận có thẻ khi backend trả thẻ.", Proposal),
        new("update_proposal_contacts", "Sửa riêng liên hệ hoặc bên bốc/dỡ tại các điểm đã có của đề xuất. CUSTOMER=khách tự bố trí, COMPANY=thuê công ty. Chỉ cập nhật điểm và trường Admin yêu cầu; không tự đoán. Dùng proposalId/version/fingerprint và clientKey đúng điểm từ ngữ cảnh. Chỉ gửi tên người liên hệ hoặc điện thoại Admin thực sự cung cấp cho điểm đó. Điện thoại là chuỗi, giữ 0 đầu. Hỏi lại nếu chưa phân biệt được điểm. Không ghi yêu cầu vận chuyển.",
            Schema("""{"type":"object","properties":{"proposalId":{"type":"string","format":"uuid"},"version":{"type":"integer"},"fingerprint":{"type":"string","minLength":64,"maxLength":64},"stops":{"type":"array","minItems":1,"maxItems":30,"items":{"type":"object","properties":{"clientKey":{"type":"string","format":"uuid"},"contactName":{"type":"string"},"contactPhone":{"type":"string"},"handlingProvider":{"type":"string","enum":["CUSTOMER","COMPANY"]}},"required":["clientKey"],"additionalProperties":false}}},"required":["proposalId","version","fingerprint","stops"],"additionalProperties":false}""")),
        new("create_request_draft", "Kiểm có thẻ xác nhận đang dùng cho đề xuất thực theo proposalId/version. Nếu chưa có đề xuất, hãy dùng prepare hoặc hỏi dữ kiện thiếu. Model không có quyền lưu yêu cầu.",
            Schema("""{"type":"object","properties":{"proposalId":{"type":"string","format":"uuid"},"version":{"type":"integer"}},"required":["proposalId","version"],"additionalProperties":false}""")),
        new("present_request_result", "Hiển thị bản xem trước hoặc đọc lại biên nhận đã có. Truyền proposalId, version, fingerprint và cardId từ ngữ cảnh backend. Dùng Receipt để đọc kết quả đã xác nhận trước đó. Công cụ chỉ đọc.",
            Schema("""{"type":"object","properties":{"proposalId":{"type":"string","format":"uuid"},"version":{"type":"integer"},"fingerprint":{"type":"string","minLength":64,"maxLength":64},"cardId":{"type":"string","format":"uuid"},"kind":{"type":"string","enum":["Preview","Receipt"]}},"required":["proposalId","version","fingerprint","cardId","kind"],"additionalProperties":false}""")),
        new("geocode_address", "Gợi ý ứng viên địa chỉ; không xác nhận vị trí. Admin phải dùng bản đồ trong bản xem trước.",
            Schema("""{"type":"object","properties":{"address":{"type":"string","minLength":5,"maxLength":300}},"required":["address"],"additionalProperties":false}"""))
    ];

    public static void Check(string name, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new AiToolArgumentsException("$", "Đối tượng JSON.", "Type");
        if (args.GetRawText().Length > 30000) throw new AiToolArgumentsException("$", "Tối đa 30.000 ký tự.", "Limit");
        if (name is "validate_request_proposal" or "prepare_request_draft")
        {
            AiProposalToolInput.Check(args);
            return;
        }
        var definition = Definitions.SingleOrDefault(t => t.Name == name) ?? throw new JsonException();
        var allowed = definition.Schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet();
        var properties = args.EnumerateObject().Select(p => p.Name).ToArray();
        if (properties.Distinct().Count() != properties.Length || properties.Any(p => !allowed.Contains(p))) throw new JsonException();
        if (name is "get_request_context" or "preview_transport_plan" && args.TryGetProperty("requestCode", out var code) &&
            (code.ValueKind != JsonValueKind.String || code.GetString()?.Trim().Length is not (>= 1 and <= 100))) throw new JsonException();
        if (definition.Schema.TryGetProperty("required", out var required) && required.EnumerateArray()
            .Any(p => !args.TryGetProperty(p.GetString()!, out _))) throw new JsonException();
        if (name == "preview_transport_plan") ReadPreview(args);
        if (name == "preview_handling_price" && (args.GetProperty("source").GetString() is not ("Proposal" or "Request") || args.TryGetProperty("requestCode",out var handlingCode) && (handlingCode.ValueKind != JsonValueKind.String || handlingCode.GetString()?.Trim().Length is not (>=1 and <=100)))) throw new JsonException();
        if (name == "analyze_transport")
        {
            if (args.GetProperty("action").GetString() is not ("Calculate" or "Optimize" or "Review" or "Drivers") ||
                args.GetProperty("source").GetString() is not ("Proposal" or "Request")) throw new JsonException();
            if (args.TryGetProperty("requestCode", out var requestCode) &&
                (requestCode.ValueKind != JsonValueKind.String || requestCode.GetString()?.Trim().Length is not (>= 1 and <= 100))) throw new JsonException();
            if (args.TryGetProperty("scenarioId", out var scenario) && (!scenario.TryGetGuid(out var id) || id == Guid.Empty)) throw new JsonException();
            if (args.TryGetProperty("checkDrivers", out var checkDrivers) && checkDrivers.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException();
            if (args.TryGetProperty("checkDrivers", out _) && args.GetProperty("action").GetString() is "Review" or "Drivers") throw new JsonException();
            if (args.GetProperty("source").GetString() == "Proposal" && args.TryGetProperty("requestCode", out _)) throw new JsonException();
        }
        if (name == "search_customers")
        {
            if (args.TryGetProperty("purpose", out var purpose) && (purpose.ValueKind != JsonValueKind.String ||
                purpose.GetString() is not ("Lookup" or "ClarifyLookup" or "SelectForDraft" or "ChangeDraftCustomer"))) throw new JsonException();
            var query = args.GetProperty("query").GetString()?.Trim();
            if (query is null || query.Length is < 2 or > 100 ||
                (args.TryGetProperty("page", out var p) && (!p.TryGetInt32(out var page) || page is < 1 or > 100))) throw new JsonException();
        }
        if (name == "geocode_address" && args.GetProperty("address").GetString()?.Length is not (>= 5 and <= 300)) throw new JsonException();
        if (name == "present_request_result" &&
            (!args.GetProperty("proposalId").TryGetGuid(out _) || !args.GetProperty("cardId").TryGetGuid(out _) ||
             !args.GetProperty("version").TryGetInt64(out var referenceVersion) || referenceVersion < 1 ||
             args.GetProperty("fingerprint").GetString() is not { Length: 64 } fingerprint || !fingerprint.All(char.IsAsciiHexDigit) ||
             args.GetProperty("kind").GetString() is not ("Preview" or "Receipt"))) throw new JsonException();
        if (name == "update_proposal_contacts")
        {
            if (!args.GetProperty("proposalId").TryGetGuid(out _) ||
                !args.GetProperty("version").TryGetInt64(out var proposalVersion) || proposalVersion < 1 ||
                args.GetProperty("fingerprint").GetString() is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
                args.GetProperty("stops") is not { ValueKind: JsonValueKind.Array } stops || stops.GetArrayLength() is < 1 or > 30)
                throw new JsonException();
            var keys = new HashSet<Guid>();
            foreach (var stop in stops.EnumerateArray())
            {
                if (stop.ValueKind != JsonValueKind.Object || !stop.TryGetProperty("clientKey", out var key) ||
                    !key.TryGetGuid(out var id) || id == Guid.Empty || !keys.Add(id)) throw new JsonException();
                var fields = stop.EnumerateObject().ToArray();
                if (fields.Length is < 2 or > 4 || fields.Select(field => field.Name).Distinct().Count() != fields.Length ||
                    fields.Any(field => field.Name is not ("clientKey" or "contactName" or "contactPhone" or "handlingProvider") ||
                        field.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(field.Value.GetString()))) throw new JsonException();
                if (stop.TryGetProperty("handlingProvider", out var provider) && provider.GetString() is not ("CUSTOMER" or "COMPANY")) throw new JsonException();
            }
        }
        if (name == "create_request_draft" && (!args.GetProperty("proposalId").TryGetGuid(out _) ||
            !args.GetProperty("version").TryGetInt64(out var version) || version < 1)) throw new JsonException();
    }
    internal static bool IsOffsetDate(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
        Regex.IsMatch(text, @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})\z", RegexOptions.CultureInvariant) &&
        value.TryGetDateTimeOffset(out _);

    internal static AiPlanPreviewInput ReadPreview(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any(p => p.Name is not ("startAt" or "desiredDeliveryAt" or "requestCode" or "areaOnly" or "suggestOrder" or "checkDrivers" or "scenarioId" or "useOriginal")) ||
            args.EnumerateObject().Select(p => p.Name).Distinct().Count() != args.EnumerateObject().Count()) throw new JsonException();
        foreach (var p in args.EnumerateObject().Where(p => p.Name is "startAt" or "desiredDeliveryAt"))
        {
            if (!IsOffsetDate(p.Value)) throw new JsonException();
        }
        bool Flag(string name) => args.TryGetProperty(name, out var value) && value.GetBoolean();
        Guid? scenarioId = args.TryGetProperty("scenarioId", out var reference)
            ? reference.TryGetGuid(out var id) && id != Guid.Empty ? id : throw new JsonException()
            : null;
        var input = new AiPlanPreviewInput(args.TryGetProperty("startAt", out var start) ? start.GetDateTimeOffset() : null,
            args.TryGetProperty("desiredDeliveryAt", out var desired) ? desired.GetDateTimeOffset() : null,
            Flag("suggestOrder"), Flag("checkDrivers"), Flag("areaOnly"), scenarioId, Flag("useOriginal"));
        if (input.AreaOnly && (input.HasOverrides || input.SuggestOrder || input.CheckDrivers || scenarioId.HasValue || input.UseOriginal))
            throw new AiToolArgumentsException("$.areaOnly", "Chỉ truyền areaOnly=true và mã hồ sơ nếu cần để kiểm vùng.", "Combination");
        if (scenarioId.HasValue && input.UseOriginal)
            throw new AiToolArgumentsException("$.scenarioId", "Không kết hợp phương án tham chiếu với dữ kiện gốc.", "Combination");
        if (scenarioId.HasValue && !input.CheckDrivers && !input.HasOverrides && !input.SuggestOrder)
            throw new AiToolArgumentsException("$.scenarioId", "Kèm startAt, desiredDeliveryAt, suggestOrder=true hoặc checkDrivers=true khi tham chiếu phương án.", "Required");
        if (input.UseOriginal && (!input.CheckDrivers || input.HasOverrides || input.SuggestOrder))
            throw new AiToolArgumentsException("$.useOriginal", "Chỉ dùng useOriginal=true với checkDrivers=true để kiểm giờ và thứ tự gốc.", "Combination");
        if (input.CheckDrivers && !input.HasOverrides && !input.SuggestOrder && !input.UseOriginal && !scenarioId.HasValue)
            throw new AiToolArgumentsException("$.scenarioId", "Dùng ID phương án đang hỏi, hoặc useOriginal=true khi Admin muốn kiểm phương án gốc.", "Required");
        return input;
    }
}
