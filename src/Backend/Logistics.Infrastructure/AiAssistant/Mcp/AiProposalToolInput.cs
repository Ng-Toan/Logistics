using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Infrastructure.AiAssistant.Mcp;

// The draft DTO serves WPF and persistence too. Describe only the model's input, including
// the number types that System.Text.Json cannot infer from the exact-decimal converters.
internal static class AiProposalToolInput
{
    private static readonly string[] PrivateFields = ["id", "windowStartAt", "windowEndAt", "locationConfirmationToken"];
    private static readonly IReadOnlyDictionary<string, int> DecimalScales = new Dictionary<string, int>
    {
        ["latitude"] = 6, ["longitude"] = 6, ["quantity"] = 3, ["weightKg"] = 3, ["declaredValue"] = 2
    };

    internal static readonly JsonElement Schema = AiJson.Element(Object(new()
    {
        ["payload"] = Object(new()
        {
            ["sourceType"] = Choice("Manual"),
            ["customerId"] = Field("integer", "ID số nguyên của khách từ tool hoặc lựa chọn Admin; chưa biết thì bỏ qua.", nullable: true),
            ["requestedPickupAt"] = Date("Thời điểm bắt đầu lấy hàng, ví dụ 2026-12-08T08:00:00+07:00."),
            ["requestedDeliveryAt"] = Date("Giờ mong muốn hoàn tất giao, ví dụ 2026-12-08T13:00:00+07:00."),
            ["stops"] = Array(30, Object(new()
            {
                ["clientKey"] = Key("Tham chiếu duy nhất của điểm, ví dụ lay_1 hoặc giao_1. Backend cấp UUID. Khi sửa, sao nguyên clientKey backend đã trả, không tự tạo UUID."),
                ["stopType"] = Choice("PICKUP", "DELIVERY"),
                ["sequenceNumber"] = Field("integer", "Thứ tự điểm, bắt đầu từ 1. Các điểm lấy đứng trước điểm giao."),
                ["handlingProvider"] = Choice(["CUSTOMER", "COMPANY"], "Bên bốc/dỡ tại chính điểm này (CUSTOMER hoặc COMPANY); chưa biết thì bỏ qua."),
                ["contactName"] = Field("string", "Người trực tiếp giao hoặc nhận hàng tại chính điểm này; bỏ nếu chưa biết.", nullable: true),
                ["contactPhone"] = Field("string", "Số điện thoại của người liên hệ tại chính điểm này, giữ 0 đầu; bỏ nếu chưa biết.", nullable: true),
                ["address"] = Text(), ["note"] = Text(),
                ["latitude"] = Number("latitude", "Vĩ độ từ dữ kiện đã có hoặc ứng viên geocode; chưa biết thì bỏ qua."),
                ["longitude"] = Number("longitude", "Kinh độ từ dữ kiện đã có hoặc ứng viên geocode; chưa biết thì bỏ qua.")
            }, "clientKey")),
            ["cargoLots"] = Array(100, Object(new()
            {
                ["clientKey"] = Key("Tham chiếu duy nhất của lô, ví dụ lo_1. Backend cấp UUID. Khi sửa, sao nguyên clientKey backend đã trả, không tự tạo UUID."),
                ["cargoName"] = Text(), ["unit"] = Text(), ["handlingNote"] = Text(),
                ["pickupStopKey"] = Key("Sao đúng clientKey của điểm PICKUP trong stops khi đã xác định liên kết."),
                ["deliveryStopKey"] = Key("Sao đúng clientKey của điểm DELIVERY trong stops khi đã xác định liên kết."),
                ["quantity"] = Number("quantity", "Số lượng theo đơn vị đã khai."),
                ["weightKg"] = Number("weightKg", "Tổng kg của cả lô. Ví dụ 1.500 kg theo cách viết tiếng Việt truyền thành 1500."),
                ["declaredValue"] = Number("declaredValue", "Giá trị khai báo bằng số.")
            }, "clientKey"))
        }, description: "Đề xuất có thể thiếu dữ kiện nghiệp vụ. Bỏ thuộc tính chưa biết; gửi mảng rỗng hoặc bỏ mảng nếu chưa có dòng.")
    }, "payload"));

    private static JsonObject Object(JsonObject fields, string? required = null, string? description = null)
    {
        var schema = Field("object", description);
        schema["properties"] = fields;
        schema["additionalProperties"] = false;
        if (required is not null) schema["required"] = new JsonArray(JsonValue.Create(required));
        return schema;
    }
    private static JsonObject Field(string type, string? description = null, bool nullable = false)
    {
        var schema = new JsonObject { ["type"] = nullable ? new JsonArray(JsonValue.Create(type), JsonValue.Create("null")) : JsonValue.Create(type) };
        if (description is not null) schema["description"] = description;
        return schema;
    }
    private static JsonObject Choice(params string[] values) => Choice(values, null);
    private static JsonObject Choice(string[] values, string? description)
    {
        var schema = Field("string", description);
        schema["enum"] = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
        return schema;
    }
    private static JsonObject Array(int max, JsonObject item)
    {
        var schema = Field("array");
        schema["items"] = item;
        schema["maxItems"] = max;
        return schema;
    }
    private static JsonObject Text() => Field("string", nullable: true);
    private static JsonObject Date(string description)
    {
        var schema = Field("string", description + " ISO 8601 có múi giờ; bỏ qua khi chưa rõ.", nullable: true);
        schema["format"] = "date-time";
        return schema;
    }
    private static JsonObject Key(string description)
    {
        var schema = Field("string", description);
        schema["minLength"] = 1;
        schema["maxLength"] = 128;
        return schema;
    }
    private static JsonObject Number(string field, string description) =>
        Field("number", $"{description} Truyền số JSON với tối đa {DecimalScales[field]} chữ số thập phân.", nullable: true);

    internal static void Check(JsonElement arguments)
    {
        CheckValue(arguments, Schema, "$", "");
        CheckReferences(arguments.GetProperty("payload"));
    }

    private static void CheckReferences(JsonElement payload)
    {
        var stops = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (payload.TryGetProperty("stops", out var rows))
            foreach (var (row, index) in rows.EnumerateArray().Select((row, index) => (row, index)))
                if (!stops.TryAdd(row.GetProperty("clientKey").GetString()!, row.TryGetProperty("stopType", out var kind) ? kind.GetString() : null))
                    throw new AiToolArgumentsException($"$.payload.stops[{index}].clientKey", "Mỗi điểm cần một tham chiếu riêng; không dùng trùng clientKey.", "DuplicateReference");
        var lots = new HashSet<string>(StringComparer.Ordinal);
        if (!payload.TryGetProperty("cargoLots", out rows)) return;
        foreach (var (row, index) in rows.EnumerateArray().Select((row, index) => (row, index)))
        {
            if (!lots.Add(row.GetProperty("clientKey").GetString()!))
                throw new AiToolArgumentsException($"$.payload.cargoLots[{index}].clientKey", "Mỗi lô cần một tham chiếu riêng; không dùng trùng clientKey.", "DuplicateReference");
            foreach (var (field, expected) in new[] { ("pickupStopKey", "PICKUP"), ("deliveryStopKey", "DELIVERY") })
                if (row.TryGetProperty(field, out var reference))
                {
                    if (!stops.TryGetValue(reference.GetString()!, out var kind))
                        throw new AiToolArgumentsException($"$.payload.cargoLots[{index}].{field}", "Dùng đúng clientKey của một điểm trong stops; nếu chưa rõ liên kết thì bỏ trường và hỏi Admin.", "UnknownReference");
                    if (kind is not null && kind != expected)
                        throw new AiToolArgumentsException($"$.payload.cargoLots[{index}].{field}", $"Tham chiếu phải trỏ tới điểm {expected}.", "ReferenceKind");
                }
        }
    }

    private static void CheckValue(JsonElement value, JsonElement schema, string path, string field)
    {
        var declared = schema.GetProperty("type");
        var nullableArray = declared.ValueKind == JsonValueKind.Array;
        var nullable = nullableArray || field == "handlingProvider";
        if (nullable && value.ValueKind == JsonValueKind.Null) return;
        var type = (nullableArray ? declared[0] : declared).GetString();
        var expected = type switch
        {
            "object" => "Đối tượng JSON.",
            "array" => "Mảng JSON.",
            "integer" => "Số nguyên JSON.",
            "number" => $"Số JSON có tối đa {DecimalScales[field]} chữ số thập phân.",
            _ => "Chuỗi JSON."
        };
        if (nullable) expected += " Có thể bỏ qua hoặc truyền null khi chưa có dữ kiện.";

        switch (type)
        {
            case "object":
                if (value.ValueKind != JsonValueKind.Object) throw new AiToolArgumentsException(path, expected, "Type");
                var fields = schema.GetProperty("properties");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in value.EnumerateObject())
                {
                    if (!fields.TryGetProperty(member.Name, out var child))
                    {
                        var safePath = PrivateFields.Contains(member.Name, StringComparer.Ordinal) ? path + "." + member.Name : path;
                        throw new AiToolArgumentsException(safePath,
                            "Chỉ dùng các trường: " + string.Join(", ", fields.EnumerateObject().Select(p => p.Name)) + ".", "UnexpectedField");
                    }
                    var childPath = path + "." + member.Name;
                    if (!seen.Add(member.Name)) throw new AiToolArgumentsException(childPath, "Chỉ khai báo trường một lần.", "DuplicateField");
                    CheckValue(member.Value, child, childPath, member.Name);
                }
                if (schema.TryGetProperty("required", out var required))
                    foreach (var key in required.EnumerateArray().Select(item => item.GetString()!))
                        if (!seen.Contains(key)) throw new AiToolArgumentsException(path + "." + key,
                            fields.GetProperty(key).TryGetProperty("description", out var note) ? note.GetString()! : "Bổ sung trường bắt buộc.", "Required");
                break;
            case "array":
                if (value.ValueKind != JsonValueKind.Array) throw new AiToolArgumentsException(path, expected, "Type");
                var max = schema.GetProperty("maxItems").GetInt32();
                if (value.GetArrayLength() > max) throw new AiToolArgumentsException(path, $"Tối đa {max} mục.", "Limit");
                var item = schema.GetProperty("items");
                var index = 0;
                foreach (var entry in value.EnumerateArray()) CheckValue(entry, item, $"{path}[{index++}]", field);
                break;
            case "integer":
                if (value.ValueKind != JsonValueKind.Number || !(field == "sequenceNumber" ? value.TryGetInt32(out _) : value.TryGetInt64(out _)))
                    throw new AiToolArgumentsException(path, expected, "Type");
                break;
            case "number":
                if (value.ValueKind != JsonValueKind.Number) throw new AiToolArgumentsException(path, expected, "Type");
                if (!ExactDecimalInput.TryParse(value.GetRawText(), DecimalScales[field], out _, allowExponent: true))
                    throw new AiToolArgumentsException(path, expected, "DecimalPrecision");
                break;
            case "string":
                if (value.ValueKind != JsonValueKind.String) throw new AiToolArgumentsException(path, expected, "Type");
                if (schema.TryGetProperty("maxLength", out var maxLength) &&
                    (string.IsNullOrWhiteSpace(value.GetString()) || value.GetString()!.Length > maxLength.GetInt32()))
                    throw new AiToolArgumentsException(path, "Tham chiếu dạng chuỗi không rỗng, tối đa 128 ký tự.", "ReferenceFormat");
                if (schema.TryGetProperty("enum", out var choices) && !choices.EnumerateArray().Any(choice => choice.GetString() == value.GetString()))
                    throw new AiToolArgumentsException(path, "Một trong: " + string.Join(", ", choices.EnumerateArray().Select(c => c.GetString())) + ".", "Enum");
                if (!schema.TryGetProperty("format", out var format)) break;
                if (format.GetString() == "uuid" && !value.TryGetGuid(out _))
                    throw new AiToolArgumentsException(path, "UUID chuẩn, ví dụ 11111111-1111-4111-8111-111111111111.", "Format");
                if (format.GetString() == "date-time" && !AiToolCatalog.IsOffsetDate(value))
                    throw new AiToolArgumentsException(path, "Ngày giờ ISO 8601 có múi giờ, ví dụ 2026-12-08T08:00:00+07:00.", "Format");
                break;
        }
    }

    internal static JsonObject ModelPayload(CreateTransportRequestDraftRequest payload)
    {
        var json = JsonSerializer.SerializeToNode(payload, AiJson.Options)!.AsObject();
        json.Remove("useFrameworkAgreement"); // Framework selection belongs to the order workflow.
        foreach (var row in json["stops"]!.AsArray().Concat(json["cargoLots"]!.AsArray()).OfType<JsonObject>())
        {
            row.Remove("volumeM3"); // Historical proposals remain readable; never sent as a model input.
            if (row["handlingProvider"] is null) row.Remove("handlingProvider");
            foreach (var field in PrivateFields) row.Remove(field);
        }
        return json;
    }
}

internal sealed class AiToolArgumentsException(string path, string expected, string kind) : Exception
{
    public AiToolArgumentIssue Issue { get; } = new(path, expected, kind);
}
