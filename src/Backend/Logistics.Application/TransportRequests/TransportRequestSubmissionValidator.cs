using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Application.TransportRequests;

public static class TransportRequestSubmissionValidator
{
    public static IReadOnlyDictionary<string, string[]> Validate(TransportRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (!request.Stops.Any(s => s.StopType == StopType.Pickup)) errors["Stops"] = ["Cần ít nhất một điểm lấy."];
        if (!request.Stops.Any(s => s.StopType == StopType.Delivery)) errors["Stops.Delivery"] = ["Cần ít nhất một điểm giao."];
        if (request.CargoLots.Count == 0) errors["CargoLots"] = ["Cần ít nhất một lô hàng."];
        foreach (var stop in request.Stops)
            if (!stop.LocationConfirmedAt.HasValue)
                errors[$"StopsById[{stop.Id}].LocationConfirmedAt"] = [$"Điểm {stop.SequenceNumber} chưa được xác nhận vị trí trên Map."];
        var stops = request.Stops.ToDictionary(s => s.Id);
        foreach (var lot in request.CargoLots)
            if (!stops.TryGetValue(lot.PickupStopId, out var pickup) || pickup.StopType != StopType.Pickup
                || !stops.TryGetValue(lot.DeliveryStopId, out var delivery) || delivery.StopType != StopType.Delivery
                || pickup.RequestId != request.Id || delivery.RequestId != request.Id || lot.RequestId != request.Id)
                errors[$"CargoLotsById[{lot.Id}].Stops"] = ["Liên kết điểm lấy/giao của lô không hợp lệ."];
        return errors;
    }
}
