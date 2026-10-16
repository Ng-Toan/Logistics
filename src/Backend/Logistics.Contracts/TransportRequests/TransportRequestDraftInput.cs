using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.TransportRequests;

public abstract class TransportRequestDraftInput : IValidatableObject
{
    [Required(ErrorMessage = "Vui lòng chọn Customer.")]
    [Range(
        typeof(long),
        "1",
        "9223372036854775807",
        ErrorMessage = "Customer không hợp lệ.")]
    public long? CustomerId { get; init; }

    public DateTimeOffset? RequestedPickupAt { get; init; }

    public DateTimeOffset? RequestedDeliveryAt { get; init; }

    [Required(ErrorMessage = "Danh sách điểm không được null.")]
    public List<RequestStopInput> Stops { get; init; } = [];

    [Required(ErrorMessage = "Danh sách lô hàng không được null.")]
    public List<CargoLotInput> CargoLots { get; init; } = [];

    public virtual IEnumerable<ValidationResult> Validate(
        ValidationContext validationContext)
    {
        if (RequestedPickupAt.HasValue && RequestedDeliveryAt.HasValue
            && RequestedDeliveryAt.Value <= RequestedPickupAt.Value)
        {
            yield return new ValidationResult(
                "Giờ giao dự kiến phải sau giờ lấy dự kiến.",
                new[] { nameof(RequestedDeliveryAt) });
        }

        if (Stops is null || CargoLots is null)
        {
            yield break;
        }

        if (Stops.Any(stop => stop is null)
            || CargoLots.Any(lot => lot is null))
        {
            yield return new ValidationResult(
                "Danh sách không được chứa điểm hoặc lô hàng null.",
                new[] { nameof(Stops), nameof(CargoLots) });

            yield break;
        }

        if (Stops.GroupBy(stop => stop.ClientKey)
            .Any(group => group.Count() > 1))
        {
            yield return new ValidationResult(
                "Khóa nhận diện của các điểm không được trùng.",
                new[] { nameof(Stops) });
        }

        if (Stops.GroupBy(stop => stop.SequenceNumber)
            .Any(group => group.Count() > 1))
        {
            yield return new ValidationResult(
                "Thứ tự điểm không được trùng trong cùng yêu cầu.",
                new[] { nameof(Stops) });
        }

        if (Stops.Where(stop => stop.Id.HasValue)
            .GroupBy(stop => stop.Id!.Value)
            .Any(group => group.Count() > 1))
        {
            yield return new ValidationResult(
                "ID các điểm đã lưu không được trùng.",
                new[] { nameof(Stops) });
        }

        if (CargoLots.Where(lot => lot.Id.HasValue)
            .GroupBy(lot => lot.Id!.Value)
            .Any(group => group.Count() > 1))
        {
            yield return new ValidationResult(
                "ID các lô đã lưu không được trùng.",
                new[] { nameof(CargoLots) });
        }

        if (CargoLots.GroupBy(lot => lot.ClientKey).Any(group => group.Count() > 1))
            yield return new ValidationResult("Khóa nhận diện của các lô không được trùng.", [nameof(CargoLots)]);

        var stopsByKey = Stops.ToLookup(stop => stop.ClientKey);

        for (var index = 0; index < CargoLots.Count; index++)
        {
            var lot = CargoLots[index];

            var pickups = stopsByKey[lot.PickupStopKey].ToArray();

            if (pickups.Length != 1
                || pickups[0].StopType != "PICKUP")
            {
                yield return new ValidationResult(
                    $"Lô hàng {index + 1} phải chọn điểm lấy PICKUP " +
                    "thuộc yêu cầu này.",
                    new[] { $"CargoLots[{index}].PickupStopKey" });
            }

            var deliveries = stopsByKey[lot.DeliveryStopKey].ToArray();

            if (deliveries.Length != 1
                || deliveries[0].StopType != "DELIVERY")
            {
                yield return new ValidationResult(
                    $"Lô hàng {index + 1} phải chọn điểm giao DELIVERY " +
                    "thuộc yêu cầu này.",
                    new[] { $"CargoLots[{index}].DeliveryStopKey" });
            }
        }
    }
}
