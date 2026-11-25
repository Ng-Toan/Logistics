namespace Logistics.Contracts.TransportRequests;

/// <summary>Checks supplied instants at save/submit time, including old drafts.</summary>
public static class TransportRequestTimeRules
{
    public static IReadOnlyDictionary<string, string[]> Validate(TransportRequestDraftInput input, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var errors = new Dictionary<string, string[]>();
        void Check(DateTimeOffset? value, string path, string label)
        {
            if (value.HasValue && value.Value < now)
                errors[path] = [$"{label} đã qua. Vui lòng chọn lại ngày và giờ Việt Nam."];
        }
        Check(input.RequestedPickupAt, nameof(input.RequestedPickupAt), "Giờ lấy dự kiến");
        Check(input.RequestedDeliveryAt, nameof(input.RequestedDeliveryAt), "Giờ giao dự kiến");
        return errors;
    }
}
