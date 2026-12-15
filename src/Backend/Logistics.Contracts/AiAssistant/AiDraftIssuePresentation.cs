using Logistics.Contracts.TransportRequests;

namespace Logistics.Contracts.AiAssistant;

public static class AiDraftIssuePresentation
{
    public static string Describe(AiValidationIssue issue, IReadOnlyList<RequestStopInput> stops)
    {
        if (issue.Field.StartsWith("Stops[", StringComparison.Ordinal) &&
            (issue.Field.EndsWith(".Latitude", StringComparison.Ordinal) || issue.Field.EndsWith(".Longitude", StringComparison.Ordinal)))
        {
            var point = Label(issue.Field[..(issue.Field.IndexOf(']') + 1)], stops);
            if (point is not null) return $"{point} – Vui lòng chọn hoặc xác nhận lại vị trí trên bản đồ.";
        }
        var field = Label(issue.Field, stops);
        return field is null ? issue.Message : $"{field} · {issue.Message}";
    }

    public static string Describe(AiValidationIssue issue, CreateTransportRequestDraftRequest payload) =>
        CargoLabel(issue.Field, payload) is { } cargo ? $"{cargo} · {issue.Message}" : Describe(issue, payload.Stops);

    public static string? InformationQuestion(AiProposalResponse proposal)
    {
        var issues = proposal.Validation.Issues;
        if (issues.Count == 0) return null;

        var requested = issues.DistinctBy(issue => (issue.Field, issue.Message))
            .Select(issue => Describe(issue, proposal.Payload)).Distinct(StringComparer.Ordinal);
        return "Bạn bổ sung hoặc sửa các thông tin sau nhé.\n" + string.Join("\n", requested.Select(text => "• " + text));
    }

    private static string? CargoLabel(string path, CreateTransportRequestDraftRequest payload)
    {
        if (!path.StartsWith("CargoLots[", StringComparison.Ordinal)) return null;
        var end = path.IndexOf(']');
        if (end <= 10 || !int.TryParse(path.AsSpan(10, end - 10), out var index) || index < 0 || index >= payload.CargoLots.Count) return null;
        var lot = payload.CargoLots[index];
        var field = path[(end + 1)..] switch
        {
            ".WeightKg" => "Tổng khối lượng (kg)", ".Quantity" => "Số lượng", ".CargoName" => "Tên hàng",
            ".Unit" => "Đơn vị", ".PickupStopKey" => "Điểm lấy", ".DeliveryStopKey" => "Điểm giao", _ => "Thông tin hàng"
        };
        var pickup = payload.Stops.FirstOrDefault(stop => stop.ClientKey == lot.PickupStopKey);
        return $"Lô {index + 1}{(string.IsNullOrWhiteSpace(lot.CargoName) ? "" : " – " + lot.CargoName)} – {field}" +
            (string.IsNullOrWhiteSpace(pickup?.Address) ? "" : $" (lấy tại {pickup.Address})");
    }

    private static string? Label(string path, IReadOnlyList<RequestStopInput> stops)
    {
        if (!path.StartsWith("Stops[", StringComparison.Ordinal)) return null;
        var end = path.IndexOf(']');
        if (end <= 6 || !int.TryParse(path.AsSpan(6, end - 6), out var index) || index < 0 || index >= stops.Count)
            return null;
        var stop = stops[index];
        var ordinal = stops.Take(index + 1).Count(item => item.StopType == stop.StopType);
        var point = stop.StopType switch { "PICKUP" => $"Điểm lấy {ordinal}", "DELIVERY" => $"Điểm giao {ordinal}", _ => $"Điểm {index + 1}" };
        var member = end + 2 < path.Length ? path[(end + 2)..] : "";
        var field = member switch
        {
            "HandlingProvider" => "Bên thực hiện bốc/dỡ", "ContactName" => "Người liên hệ", "ContactPhone" => "Số điện thoại", "Address" => "Địa chỉ",
            "Latitude" => "Vĩ độ", "Longitude" => "Kinh độ", "StopType" => "Loại điểm", "SequenceNumber" => "Thứ tự",
            _ => null
        };
        var label = field is null ? point : $"{point} – {field}";
        return string.IsNullOrWhiteSpace(stop.Address) ? label : $"{label} ({stop.Address})";
    }
}
