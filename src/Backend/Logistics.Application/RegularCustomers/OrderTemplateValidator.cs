using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.RegularCustomers;
using Logistics.Domain.Enums;

namespace Logistics.Application.RegularCustomers;

public static class OrderTemplateValidator
{
    public static void ValidateStructure(UpsertOrderTemplateRequest request)
    {
        if (request.Stops is null || request.Stops.Count < 2)
        {
            throw new BadRequestException("Mẫu vận chuyển phải có ít nhất 1 điểm lấy và 1 điểm giao.");
        }

        if (request.Lots is null || request.Lots.Count < 1)
        {
            throw new BadRequestException("Mẫu vận chuyển phải có ít nhất 1 lô hàng.");
        }

        var keys = new HashSet<Guid>();
        var sequences = new HashSet<int>();
        var stopTypes = new Dictionary<Guid, StopType>();

        foreach (var stop in request.Stops)
        {
            if (stop is null)
            {
                throw new BadRequestException("Danh sách điểm mẫu chứa phần tử không hợp lệ.");
            }

            if (stop.ClientKey == Guid.Empty)
            {
                throw new BadRequestException("Điểm mẫu phải có khóa nhận diện (ClientKey).");
            }

            if (!stop.SavedAddressId.HasValue && (string.IsNullOrWhiteSpace(stop.Address) || stop.Address.Trim().Length < 5 || stop.Address.Trim().Length > 500))
            {
                throw new BadRequestException("Địa chỉ điểm mẫu phải từ 5 đến 500 ký tự.");
            }

            if (!keys.Add(stop.ClientKey))
            {
                throw new BadRequestException("Khóa nhận diện (ClientKey) của các điểm mẫu không được trùng nhau.");
            }

            if (stop.SequenceNumber <= 0)
            {
                throw new BadRequestException("Thứ tự điểm mẫu phải lớn hơn 0.");
            }

            if (!sequences.Add(stop.SequenceNumber))
            {
                throw new BadRequestException($"Thứ tự điểm mẫu bị trùng ({stop.SequenceNumber}).");
            }

            var stopType = stop.StopType?.Trim().ToUpperInvariant() switch
            {
                "PICKUP" => StopType.Pickup,
                "DELIVERY" => StopType.Delivery,
                _ => throw new BadRequestException("Loại điểm mẫu phải là PICKUP hoặc DELIVERY.")
            };

            stopTypes[stop.ClientKey] = stopType;
        }

        if (!stopTypes.Values.Contains(StopType.Pickup) || !stopTypes.Values.Contains(StopType.Delivery))
        {
            throw new BadRequestException("Mẫu vận chuyển phải có ít nhất 1 điểm lấy (PICKUP) và 1 điểm giao (DELIVERY).");
        }

        var maxPickupSequence = request.Stops
            .Where(s => stopTypes[s!.ClientKey] == StopType.Pickup)
            .Max(s => s!.SequenceNumber);
        var minDeliverySequence = request.Stops
            .Where(s => stopTypes[s!.ClientKey] == StopType.Delivery)
            .Min(s => s!.SequenceNumber);
        if (maxPickupSequence >= minDeliverySequence)
        {
            throw new BadRequestException("Tất cả điểm lấy hàng (PICKUP) trong mẫu phải có thứ tự trước điểm giao hàng (DELIVERY).");
        }

        foreach (var lot in request.Lots)
        {
            if (lot is null)
            {
                throw new BadRequestException("Danh sách lô hàng mẫu chứa phần tử không hợp lệ.");
            }

            if (string.IsNullOrWhiteSpace(lot.CargoName))
            {
                throw new BadRequestException("Tên hàng hóa trong mẫu không được để trống.");
            }

            if (string.IsNullOrWhiteSpace(lot.Unit))
            {
                throw new BadRequestException("Đơn vị tính trong mẫu không được để trống.");
            }

            if (lot.Quantity is null || lot.Quantity <= 0 || lot.Quantity > 99999999999.999m || decimal.Round(lot.Quantity.Value, 3) != lot.Quantity.Value)
            {
                throw new BadRequestException("Số lượng lô hàng mẫu phải lớn hơn 0 và tối đa 3 chữ số thập phân.");
            }

            if (lot.WeightKg is null || lot.WeightKg <= 0 || lot.WeightKg > 99999999999.999m || decimal.Round(lot.WeightKg.Value, 3) != lot.WeightKg.Value)
            {
                throw new BadRequestException("Khối lượng (kg) lô hàng mẫu phải lớn hơn 0 và tối đa 3 chữ số thập phân.");
            }

            if (lot.PickupStopKey == lot.DeliveryStopKey)
            {
                throw new BadRequestException("Điểm lấy và điểm giao của lô hàng mẫu phải khác nhau.");
            }

            if (!stopTypes.TryGetValue(lot.PickupStopKey, out var pickupType) || pickupType != StopType.Pickup)
            {
                throw new BadRequestException("Điểm lấy của lô hàng mẫu không tồn tại hoặc không phải PICKUP.");
            }

            if (!stopTypes.TryGetValue(lot.DeliveryStopKey, out var deliveryType) || deliveryType != StopType.Delivery)
            {
                throw new BadRequestException("Điểm giao của lô hàng mẫu không tồn tại hoặc không phải DELIVERY.");
            }
        }
    }

    public static string ParseHandlingProvider(string? value)
        => value?.Trim().ToUpperInvariant() switch
        {
            "CUSTOMER" => "CUSTOMER",
            "COMPANY" => "COMPANY",
            _ => throw new BadRequestException("Bên bốc/dỡ phải là CUSTOMER hoặc COMPANY.")
        };

    public static StopType ParseStopType(string? value)
        => value?.Trim().ToUpperInvariant() switch
        {
            "PICKUP" => StopType.Pickup,
            "DELIVERY" => StopType.Delivery,
            _ => throw new BadRequestException("Loại điểm phải là PICKUP hoặc DELIVERY.")
        };

    public static string ToApiStopType(StopType stopType) => stopType switch
    {
        StopType.Pickup => "PICKUP",
        StopType.Delivery => "DELIVERY",
        _ => throw new InvalidOperationException($"Unsupported stop type: {stopType}.")
    };
}
