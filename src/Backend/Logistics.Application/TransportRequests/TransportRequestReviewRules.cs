using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Application.TransportRequests;

public static class TransportRequestReviewRules
{
    public static IReadOnlyDictionary<string, string[]> ValidateAction(TransportRequestVersionRequest request)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), results, true);
        return results.SelectMany(r => r.MemberNames.Select(m => (Member: m, Message: r.ErrorMessage!)))
            .GroupBy(r => r.Member).ToDictionary(g => g.Key, g => g.Select(r => r.Message).Distinct().ToArray());
    }

    // Reuse structural/input rules, deliberately without the future-time clock.
    public static IReadOnlyDictionary<string, string[]> ValidateApproval(TransportRequest request)
    {
        var errors = TransportRequestSubmissionValidator.Validate(request).ToDictionary(p => p.Key, p => p.Value);
        if (errors.Count > 0) return errors;
        var keys = request.Stops.ToDictionary(s => s.Id, _ => Guid.NewGuid());
        var input = new UpdateTransportRequestDraftRequest
        {
            CustomerId = request.CustomerId, RowVersion = request.RowVersion, RequestedPickupAt = request.RequestedPickupAt,
            RequestedDeliveryAt = request.RequestedDeliveryAt,
            Stops = request.Stops.Select(s => new RequestStopInput
            {
                Id = s.Id, ClientKey = keys[s.Id], StopType = s.StopType == StopType.Pickup ? "PICKUP" : "DELIVERY",
                SequenceNumber = s.SequenceNumber, ContactName = s.ContactName, ContactPhone = s.ContactPhone,
                Address = s.Address, Latitude = s.Latitude, Longitude = s.Longitude,
                WindowStartAt = s.WindowStartAt, WindowEndAt = s.WindowEndAt, Note = s.Note
            }).ToList(),
            CargoLots = request.CargoLots.Select(l => new CargoLotInput
            {
                Id = l.Id, CargoName = l.CargoName, Quantity = l.Quantity, Unit = l.Unit,
                WeightKg = l.WeightKg, VolumeM3 = l.VolumeM3, DeclaredValue = l.DeclaredValue,
                PickupStopKey = keys[l.PickupStopId], DeliveryStopKey = keys[l.DeliveryStopId], HandlingNote = l.HandlingNote
            }).ToList()
        };
        foreach (var error in TransportRequestDraftValidator.Validate(input)) errors[error.Key] = error.Value;
        var weight = request.CargoLots.Sum(l => l.WeightKg);
        var volume = request.CargoLots.Sum(l => l.VolumeM3 ?? 0m);
        if (weight > 99999999999.999m || volume > 99999999999.999m)
            errors["CargoLots"] = ["Tổng khối lượng hoặc thể tích vượt giới hạn dữ liệu."];
        return errors;
    }

    public static IReadOnlyList<TransportRequestReviewWarning> Warnings(TransportRequest request,
        DateTimeOffset now, IReadOnlyList<long>? outsideStopIds = null)
    {
        var warnings = new List<TransportRequestReviewWarning>();
        if (outsideStopIds?.Count > 0 || (outsideStopIds is null && request.GeographicStatus == GeographicStatus.OutsideWarning))
            warnings.Add(new("OutsideServiceArea", "Có điểm ngoài vùng phục vụ; cần xác nhận cảnh báo trước khi duyệt.", outsideStopIds ?? []));
        var elapsed = request.Stops.Where(s => s.WindowStartAt <= now || s.WindowEndAt <= now).Select(s => s.Id).ToArray();
        if (request.RequestedPickupAt <= now || request.RequestedDeliveryAt <= now || elapsed.Length > 0)
            warnings.Add(new("RequestedTimeElapsed", "Ngày giờ mong muốn hoặc khung giờ đã qua; cần xem xét khả năng thực hiện.", elapsed));
        return warnings;
    }
}
