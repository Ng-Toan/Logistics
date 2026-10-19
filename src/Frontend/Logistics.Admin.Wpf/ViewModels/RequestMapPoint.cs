using System.Collections.ObjectModel;
using System.Globalization;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class RequestMapPoint : BaseViewModel
{
    public RequestMapStop Input { get; }
    public Guid ClientKey => Input.ClientKey;
    public string StopType => Input.StopType;
    public string Label => $"{Input.SequenceNumber}. {(Input.StopType == "PICKUP" ? "Lấy" : "Giao")}";
    private string _address, _message = "";
    private bool _confirmed, _checking;
    private bool _areaCheckFailed;
    private bool _addressDecisionRequired, _reverseLoading;
    private string _pinAddress = "", _reverseMessage = "";
    private bool? _area;
    public decimal? Latitude { get; private set; }
    public decimal? Longitude { get; private set; }
    public long Revision { get; private set; }
    public ObservableCollection<GeocodingCandidateDto> Candidates { get; } = [];
    public event Action<RequestMapPoint>? LocationChanged;
    public RequestMapPoint(RequestMapStop input)
    {
        Input = input; _address = input.Address;
        if (RequestMapCoordinates.TryRead(input.LatitudeText, input.LongitudeText, out var lat, out var lon))
        { Latitude = lat; Longitude = lon; _confirmed = input.HasCurrentConfirmation; }
    }
    public string Address
    {
        get => _address;
        set { if (SetProperty(ref _address, value ?? "")) Invalidate(); }
    }
    public string Message { get => _message; internal set => SetProperty(ref _message, value); }
    public bool AddressDecisionRequired { get => _addressDecisionRequired; private set { if (SetProperty(ref _addressDecisionRequired, value)) Notify(); } }
    public bool ReverseLoading { get => _reverseLoading; internal set => SetProperty(ref _reverseLoading, value); }
    public string PinAddress { get => _pinAddress; internal set { if (SetProperty(ref _pinAddress, value)) OnPropertyChanged(nameof(CanUsePinAddress)); } }
    public string ReverseMessage { get => _reverseMessage; internal set => SetProperty(ref _reverseMessage, value); }
    public bool CanUsePinAddress => AddressDecisionRequired && !string.IsNullOrWhiteSpace(PinAddress);
    internal void BeginAddressDecision()
    {
        PinAddress = ""; ReverseMessage = "Đang tìm gợi ý tại ghim…";
        ReverseLoading = true; AddressDecisionRequired = true;
    }
    internal void ResolveAddressDecision(bool useSuggestion)
    {
        if (!AddressDecisionRequired || (useSuggestion && !CanUsePinAddress)) return;
        var suggestion = PinAddress;
        AddressDecisionRequired = false; ReverseLoading = false;
        PinAddress = ""; ReverseMessage = "";
        if (useSuggestion) Address = suggestion;
        else Message = "Đã giữ địa chỉ nhập. Hãy bảo đảm địa chỉ phù hợp với ghim.";
        OnPropertyChanged(nameof(CanUsePinAddress));
    }
    public bool IsChecking { get => _checking; internal set { if (SetProperty(ref _checking, value)) Notify(); } }
    public bool? IsInServiceArea { get => _area; internal set { if (SetProperty(ref _area, value)) Notify(); } }
    public bool IsConfirmed => _confirmed;
    // Presentation only: an unavailable/failed check is distinct from a valid outside result.
    public bool AreaCheckFailed { get => _areaCheckFailed; internal set => SetProperty(ref _areaCheckFailed, value); }
    public bool HasCoordinate => Latitude.HasValue && Longitude.HasValue;
    public bool IsValid => Address.Trim().Length >= 5 && HasCoordinate && !AddressDecisionRequired;
    public string CoordinateText => HasCoordinate
        ? string.Create(CultureInfo.InvariantCulture, $"Vĩ độ: {Latitude:0.000000} · Kinh độ: {Longitude:0.000000}") : "Chưa xác định vị trí";
    public string ConfirmationText => IsConfirmed ? "Đã xác nhận vị trí" : "Chưa xác nhận vị trí";
    public string AreaText => IsChecking ? "Đang kiểm tra vùng…" : IsInServiceArea switch
    { true => "Trong vùng phục vụ", false => "Cảnh báo: ngoài vùng phục vụ", null => "Chưa kiểm được vùng phục vụ" };
    public void SetCoordinate(double latitude, double longitude)
    {
        var coordinate = RequestMapCoordinates.Normalize(latitude, longitude);
        Latitude = coordinate.Latitude; Longitude = coordinate.Longitude; Invalidate();
    }
    private void Invalidate()
    {
        Revision++; _confirmed = false; _area = null; AreaCheckFailed = false; Candidates.Clear(); Message = "";
        AddressDecisionRequired = false; ReverseLoading = false; PinAddress = ""; ReverseMessage = "";
        Notify(); LocationChanged?.Invoke(this);
    }
    public void Confirm()
    {
        if (IsValid && !IsChecking && IsInServiceArea.HasValue) { Revision++; _confirmed = true; Notify(); }
    }
    private void Notify()
    {
        foreach (var name in new[] { nameof(IsValid), nameof(IsConfirmed), nameof(HasCoordinate),
            nameof(CoordinateText), nameof(ConfirmationText), nameof(AreaText), nameof(CanUsePinAddress) }) OnPropertyChanged(name);
    }
}
