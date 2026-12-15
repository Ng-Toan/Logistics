using System.Globalization;
using Logistics.Contracts.TransportRequests;
using Logistics.Admin.Wpf.Services.Maps;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class TransportRequestStopEditorItem : RequestEditorRow
{
    private string? _handlingProvider;
    public string? HandlingProvider { get => _handlingProvider; set { if (SetProperty(ref _handlingProvider, value)) OnPropertyChanged(nameof(HandlingLabel)); } }
    public string HandlingLabel => Logistics.Contracts.Quotations.HandlingProviderLabels.Describe(HandlingProvider);
    public IReadOnlyList<Logistics.Contracts.Quotations.HandlingProviderChoice> HandlingChoices => Logistics.Contracts.Quotations.HandlingProviderLabels.Choices;
    private int _sequenceNumber;
    private string _stopType = "PICKUP";
    private string _contactName = string.Empty;
    private string _contactPhone = string.Empty;
    private string _address = string.Empty;
    private string _latitudeText = string.Empty;
    private string _longitudeText = string.Empty;
    private string _windowStartText = string.Empty;
    private string _windowEndText = string.Empty;
    private string _note = string.Empty;

    // ID database: null khi thêm điểm mới.
    public long? Id { get; set; }

    // Khóa của điểm trong phiên chỉnh sửa form.
    public Guid ClientKey { get; init; } = Guid.NewGuid();
    private string? _sequenceText;
    public string SequenceText
    {
        get => _sequenceText ?? SequenceNumber.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (SetProperty(ref _sequenceText, value))
            {
                _sequenceNumber = int.TryParse(value, System.Globalization.NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
                OnPropertyChanged(nameof(SequenceNumber)); OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }
    public IReadOnlyList<string> StopTypeChoices { get; } = ["Lấy", "Giao"];
    public string StopTypeText
    {
        get => StopType switch { "PICKUP" => "Lấy", "DELIVERY" => "Giao", _ => StopType };
        set => StopType = value.Trim().Normalize().ToUpperInvariant() switch { "LẤY" => "PICKUP", "GIAO" => "DELIVERY", _ => value };
    }
    public string? LocationConfirmationToken { get; set; }
    public DateTimeOffset? LocationConfirmedAt { get; private set; }
    public string LocationConfirmationText => LocationConfirmationToken is not null || LocationConfirmedAt.HasValue
        ? "Đã xác nhận" : "Chưa xác nhận";
    private void InvalidateLocation()
    {
        LocationConfirmationToken = null; LocationConfirmedAt = null;
        OnPropertyChanged(nameof(LocationConfirmationText));
    }
    public void SetLocationReceipt(string token)
    {
        LocationConfirmationToken = token;
        OnPropertyChanged(nameof(LocationConfirmationText));
    }
    public void ApplySavedConfirmation(DateTimeOffset? confirmedAt)
    {
        LocationConfirmedAt = confirmedAt;
        LocationConfirmationToken = null;
        OnPropertyChanged(nameof(LocationConfirmationText));
    }

    public RequestStopLocationSnapshot CaptureLocationRequest() =>
        new(ClientKey, StopType, Address, LatitudeText, LongitudeText);

    public bool TryApplyLocationSelection(
        RequestStopLocationSnapshot snapshot,
        RequestStopLocationSelection? selection)
    {
        // A late result must not overwrite a different stop or subsequent edits.
        if (selection is null || snapshot.ClientKey != ClientKey
            || selection.ClientKey != ClientKey
            || snapshot.StopType != StopType || snapshot.Address != Address
            || snapshot.LatitudeText != LatitudeText || snapshot.LongitudeText != LongitudeText)
            return false;

        if (!IsValidLocation(selection))
            return false;

        Address = selection.Address.Trim();
        LatitudeText = selection.Latitude.ToString(CultureInfo.InvariantCulture);
        LongitudeText = selection.Longitude.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    public static bool IsValidLocation(RequestStopLocationSelection selection) =>
        !string.IsNullOrWhiteSpace(selection.Address) && selection.Address.Trim().Length >= 5
        && selection.Latitude is >= -90m and <= 90m && selection.Longitude is >= -180m and <= 180m
        && decimal.Round(selection.Latitude, 6) == selection.Latitude
        && decimal.Round(selection.Longitude, 6) == selection.Longitude;
    internal sealed record LocationState(string Address, string Latitude, string Longitude, string? Token, DateTimeOffset? At);
    internal LocationState CaptureLocationState() => new(_address, _latitudeText, _longitudeText, LocationConfirmationToken, LocationConfirmedAt);
    internal void SetLocationState(LocationState state)
    {
        _address = state.Address; _latitudeText = state.Latitude; _longitudeText = state.Longitude;
        LocationConfirmationToken = state.Token; LocationConfirmedAt = state.At;
    }
    internal void NotifyLocationState()
    {
        foreach (var name in new[] { nameof(Address), nameof(LatitudeText), nameof(LongitudeText),
            nameof(LocationConfirmationText), nameof(DisplayLabel) }) OnPropertyChanged(name);
    }

    public int SequenceNumber
    {
        get => _sequenceNumber;
        set
        {
            if (SetProperty(ref _sequenceNumber, value))
            {
                _sequenceText = null;
                OnPropertyChanged(nameof(SequenceText));
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public string StopType
    {
        get => _stopType;
        set
        {
            if (SetProperty(ref _stopType, value))
            {
                OnPropertyChanged(nameof(StopTypeText));
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public string ContactName
    {
        get => _contactName;
        set { if (SetProperty(ref _contactName, value)) OnPropertyChanged(nameof(DisplayLabel)); }
    }

    public string ContactPhone
    {
        get => _contactPhone;
        set => SetProperty(ref _contactPhone, value);
    }

    public string Address
    {
        get => _address;
        set
        {
            var text = value ?? string.Empty;
            var locationChanged = _address.Trim() != text.Trim();
            if (SetProperty(ref _address, text))
            {
                if (locationChanged) InvalidateLocation();
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public string LatitudeText
    {
        get => _latitudeText;
        set
        {
            var same = SameCoordinate(_latitudeText, value);
            if (SetProperty(ref _latitudeText, value) && !same) InvalidateLocation();
        }
    }

    public string LongitudeText
    {
        get => _longitudeText;
        set
        {
            var same = SameCoordinate(_longitudeText, value);
            if (SetProperty(ref _longitudeText, value) && !same) InvalidateLocation();
        }
    }
    private static bool SameCoordinate(string first, string second) =>
        ExactDecimalInput.TryParse(first ?? "", 6, out var a)
        && ExactDecimalInput.TryParse(second ?? "", 6, out var b) && a == b;

    public string WindowStartText
    {
        get => _windowStartText;
        set => SetProperty(ref _windowStartText, value);
    }

    public string WindowEndText
    {
        get => _windowEndText;
        set => SetProperty(ref _windowEndText, value);
    }

    public string Note
    {
        get => _note;
        set => SetProperty(ref _note, value);
    }

    public string DisplayLabel
    {
        get
        {
            var typeText = StopType switch
            {
                "PICKUP" => "Lấy",
                "DELIVERY" => "Giao",
                _ => "Chưa chọn loại"
            };

            var addressText = string.IsNullOrWhiteSpace(Address)
                ? "Chưa nhập địa chỉ"
                : Address;

            return $"{SequenceNumber}. {typeText} — {(string.IsNullOrWhiteSpace(ContactName) ? "Chưa có liên hệ" : ContactName)} — {addressText}";
        }
    }

    public static TransportRequestStopEditorItem FromResponse(
        RequestStopResponse response)
    {
        return new TransportRequestStopEditorItem
        {
            Id = response.Id,
            SequenceNumber = response.SequenceNumber,

            StopType = response.StopType switch
            {
                "Pickup" => "PICKUP",
                "Delivery" => "DELIVERY",
                _ => response.StopType
            },

            HandlingProvider = response.HandlingProvider, ContactName = response.ContactName,
            ContactPhone = response.ContactPhone,
            Address = response.Address,

            LatitudeText = response.Latitude.ToString(
                CultureInfo.InvariantCulture),

            LongitudeText = response.Longitude.ToString(
                CultureInfo.InvariantCulture),

            WindowStartText = FormatTime(response.WindowStartAt),
            WindowEndText = FormatTime(response.WindowEndAt),
            Note = response.Note ?? string.Empty,
            LocationConfirmedAt = response.LocationConfirmedAt
        };
    }

    private static string FormatTime(DateTimeOffset? value)
    {
        return value.HasValue
            ? value.Value.ToOffset(TimeSpan.FromHours(7))
                .ToString(
                    "yyyy-MM-dd HH:mm",
                    CultureInfo.InvariantCulture)
            : string.Empty;
    }
}
