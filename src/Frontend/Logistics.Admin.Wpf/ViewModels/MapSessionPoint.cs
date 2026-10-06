using System.Globalization;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.ViewModels;

public enum MapPointKind { Pickup, Delivery }
public sealed class MapSessionPoint(string name, CoordinateDto coordinate, string? providerAddress, string source) : BaseViewModel
{
    public Guid Id { get; } = Guid.NewGuid();
    public CoordinateDto Coordinate { get; } = coordinate;
    public string? ProviderAddress { get; } = providerAddress;
    public string Source { get; } = source;
    public string DisplayAddress => string.Equals(ProviderAddress, Name, StringComparison.OrdinalIgnoreCase) ? "" :
        ProviderAddress?.StartsWith(Name + ", ", StringComparison.OrdinalIgnoreCase) == true ? ProviderAddress[(Name.Length + 2)..] : ProviderAddress ?? "";
    private string _name = name, _message = "Chưa xác minh vùng phục vụ.";
    private int _order;
    private MapPointKind _kind;
    private ServiceAreaState _area = ServiceAreaState.Unverified;
    private bool _checking;
    private bool _selected;
    public bool IsSelected { get => _selected; internal set => SetProperty(ref _selected, value); }
    public string Name { get => _name; internal set { if (SetProperty(ref _name, value)) OnPropertyChanged(nameof(DisplayAddress)); } }
    public MapPointKind Kind { get => _kind; internal set { if (SetProperty(ref _kind, value)) OnPropertyChanged(nameof(Label)); } }
    public int Order { get => _order; internal set { if (SetProperty(ref _order, value)) OnPropertyChanged(nameof(Label)); } }
    public string Label => $"{(Kind == MapPointKind.Pickup ? "L" : "G")}{Order}";
    public string CoordinateText => string.Create(CultureInfo.InvariantCulture, $"Latitude: {Coordinate.Latitude:R} · Longitude: {Coordinate.Longitude:R}");
    public ServiceAreaState Area { get => _area; internal set { if (SetProperty(ref _area, value)) OnPropertyChanged(nameof(AreaText)); } }
    public bool IsChecking { get => _checking; internal set { if (SetProperty(ref _checking, value)) OnPropertyChanged(nameof(AreaText)); } }
    public string AreaMessage { get => _message; internal set => SetProperty(ref _message, value); }
    public string AreaText => IsChecking ? "Đang kiểm tra vùng…" : Area switch
    { ServiceAreaState.Inside => "Trong vùng phục vụ", ServiceAreaState.Outside => "Cảnh báo: ngoài vùng phục vụ", _ => "Chưa xác minh vùng phục vụ" };
}
