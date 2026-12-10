using System.Globalization;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class TransportRequestCargoEditorItem : RequestEditorRow
{
    public Guid ClientKey { get; init; } = Guid.NewGuid();
    public string ImportReferenceText { get; init; } = "";
    private string _cargoName = string.Empty;
    private string _quantityText = string.Empty;
    private string _unit = string.Empty;
    private string _weightKgText = string.Empty;
    private string _volumeM3Text = string.Empty;
    private string _declaredValueText = string.Empty;
    private string _handlingNote = string.Empty;

    private Guid? _pickupStopKey;
    private Guid? _deliveryStopKey;

    // Null khi thêm lô mới.
    public long? Id { get; set; }

    // Mã cũ được giữ khi sửa; mã mới do backend sinh.
    public string CargoCode
    {
        get;
        set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(DisplayCode)); }
    } = string.Empty;

    public string DisplayCode =>
        string.IsNullOrWhiteSpace(CargoCode)
            ? "Tự sinh khi lưu"
            : CargoCode;

    public string CargoName
    {
        get => _cargoName;
        set => SetProperty(ref _cargoName, value);
    }

    public string QuantityText
    {
        get => _quantityText;
        set => SetProperty(ref _quantityText, value);
    }

    public string Unit
    {
        get => _unit;
        set => SetProperty(ref _unit, value);
    }

    public string WeightKgText
    {
        get => _weightKgText;
        set => SetProperty(ref _weightKgText, value);
    }

    // Read-only archive compatibility for older view-model consumers; no active input or validation.
    public string VolumeM3Text
    {
        get => _volumeM3Text;
        set => SetProperty(ref _volumeM3Text, value);
    }

    public string DeclaredValueText
    {
        get => _declaredValueText;
        set => SetProperty(ref _declaredValueText, value);
    }

    public string HandlingNote
    {
        get => _handlingNote;
        set => SetProperty(ref _handlingNote, value);
    }

    public Guid? PickupStopKey
    {
        get => _pickupStopKey;
        set => SetProperty(ref _pickupStopKey, value);
    }

    public Guid? DeliveryStopKey
    {
        get => _deliveryStopKey;
        set => SetProperty(ref _deliveryStopKey, value);
    }

    public static TransportRequestCargoEditorItem FromResponse(
        CargoLotResponse response,
        IReadOnlyDictionary<long, Guid> stopKeys)
    {
        if (!stopKeys.TryGetValue(
                response.PickupStopId,
                out var pickupKey)
            || !stopKeys.TryGetValue(
                response.DeliveryStopId,
                out var deliveryKey))
        {
            throw new InvalidOperationException(
                "Không tìm thấy điểm lấy/giao của lô hàng trong yêu cầu.");
        }

        return new TransportRequestCargoEditorItem
        {
            Id = response.Id,
            CargoCode = response.CargoCode,
            CargoName = response.CargoName,

            QuantityText = RequestNumberDisplay.Format(response.Quantity),

            Unit = response.Unit,

            WeightKgText = RequestNumberDisplay.Format(response.WeightKg),

            VolumeM3Text = response.VolumeM3.HasValue ? RequestNumberDisplay.Format(response.VolumeM3.Value) : string.Empty,

            DeclaredValueText = response.DeclaredValue?.ToString(
                CultureInfo.InvariantCulture) ?? string.Empty,

            HandlingNote = response.HandlingNote ?? string.Empty,

            PickupStopKey = pickupKey,
            DeliveryStopKey = deliveryKey
        };
    }
}
