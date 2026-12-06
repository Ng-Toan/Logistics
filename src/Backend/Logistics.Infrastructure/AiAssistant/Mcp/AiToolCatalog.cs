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
        new("search_customers", "Tra cứu khách theo mã/tên, tối đa 10/trang. purpose Lookup (mặc định) chỉ đọc; ClarifyLookup phát lựa chọn làm rõ khách đang xem; SelectForDraft để chọn khách khi soạn; ChangeDraftCustomer khi Admin yêu cầu đổi khách. Không tự đổi khách đề xuất.",
            Schema("""{"type":"object","properties":{"query":{"type":"string","minLength":2,"maxLength":100},"page":{"type":"integer","minimum":1,"maximum":100},"purpose":{"type":"string","enum":["Lookup","ClarifyLookup","SelectForDraft","ChangeDraftCustomer"]}},"required":["query"],"additionalProperties":false}""")),
        new("get_request_context", "Đọc yêu cầu theo mã đầy đủ. Bỏ requestCode chỉ khi hội thoại đã gắn một yêu cầu. Không nhận ID hay phiên bản do model cung cấp.", Request),
        new("validate_request_proposal", "Kiểm payload đề xuất theo validator nghiệp vụ, không lưu yêu cầu.", Proposal),
        new("preview_transport_plan", "Tính theo requestCode, hồ sơ gắn hội thoại hoặc đề xuất hiện hành. Truyền đúng mã đầy đủ để tính riêng cho hồ sơ trong chat chung. Bỏ giờ thử giữ mốc gốc; không nhận null. Giờ thử phải ISO 8601 đầy đủ có Z/offset, hỏi Admin khi mơ hồ. Kết quả gồm baseline, giờ gốc/giờ thử, chênh lệch với cả giờ khách gốc và giờ giả định. Chưa đặt lịch hoặc được khách đồng ý.",
            Schema("""{"type":"object","properties":{"requestCode":{"type":"string","minLength":1,"maxLength":100},"startAt":{"type":"string","format":"date-time","description":"Giờ bắt đầu thực hiện giả định, ví dụ 2026-12-25T09:00:00+07:00; không truyền để giữ giờ lấy gốc."},"desiredDeliveryAt":{"type":"string","format":"date-time","description":"Giờ giao mong muốn giả định khi Admin yêu cầu thử; không thay mốc khách yêu cầu gốc."}},"additionalProperties":false}""")),
        new("prepare_request_draft", "Chuẩn bị bản xem trước bằng payload, giữ mọi dòng đã có và UUID clientKey ổn định. Bỏ trường nghiệp vụ chưa biết. Dùng số JSON, giờ ISO 8601 có múi giờ, PICKUP/DELIVERY và tham chiếu đúng clientKey của điểm. Chỉ xác nhận có thẻ khi backend trả thẻ.", Proposal),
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
        if (name == "create_request_draft" && (!args.GetProperty("proposalId").TryGetGuid(out _) ||
            !args.GetProperty("version").TryGetInt64(out var version) || version < 1)) throw new JsonException();
    }
    internal static bool IsOffsetDate(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
        Regex.IsMatch(text, @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})\z", RegexOptions.CultureInvariant) &&
        value.TryGetDateTimeOffset(out _);

    internal static AiPlanPreviewInput ReadPreview(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any(p => p.Name is not ("startAt" or "desiredDeliveryAt" or "requestCode")) ||
            args.EnumerateObject().Select(p => p.Name).Distinct().Count() != args.EnumerateObject().Count()) throw new JsonException();
        foreach (var p in args.EnumerateObject().Where(p => p.Name != "requestCode"))
        {
            if (!IsOffsetDate(p.Value)) throw new JsonException();
        }
        return new(args.TryGetProperty("startAt", out var start) ? start.GetDateTimeOffset() : null,
            args.TryGetProperty("desiredDeliveryAt", out var desired) ? desired.GetDateTimeOffset() : null);
    }
}
