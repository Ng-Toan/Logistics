using System.Collections.ObjectModel;
using System.ComponentModel;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.ViewModels;

public enum ServiceAreaState { None, Checking, Inside, Outside, Unverified }
public sealed partial class MapTestViewModel : BaseViewModel, IDisposable
{
    private readonly IGeoApiClient _apiClient;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _areaRequests = [];
    private CancellationTokenSource? _searchCancellation;
    private long _searchVersion;
    private bool _disposed, _isSearching, _mapPickEnabled;
    private string _address = "", _previewName = "", _editName = "";
    private string _searchMessage = "Nhập địa chỉ rồi bấm Tìm địa chỉ hoặc Enter.";
    private string _collectionMessage = "";
    private GeocodingCandidateDto? _selectedResult;
    private MapSessionPoint? _preview, _selectedPoint;
    private MapRenderPoint? _companyDepot;
    private bool _loadingDepot;

    public async Task LoadCompanyDepotAsync()
    {
        if (_disposed || _loadingDepot || _companyDepot is not null || _suggestionClient is null) return;
        _loadingDepot = true;
        try
        {
            var source = await _suggestionClient.ReadCompanyDepotAsync(_lifetime.Token);
            if (_disposed) return;
            if (source is not { Verified: true } || !GeoApiClient.IsValidCoordinate(source.Coordinate))
            {
                CollectionMessage = "Kho: chưa có vị trí đã xác minh trong cấu hình công ty.";
                return;
            }
            _companyDepot = new(Guid.Empty, "Kho", source.Label, null, "Cấu hình Kho công ty",
                source.Coordinate!.Latitude!.Value, source.Coordinate.Longitude!.Value,
                "Depot", "Điểm xuất phát cố định", false);
            OnPropertyChanged(nameof(MapSnapshot));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { if (!_disposed) CollectionMessage = "Kho: chưa tải được vị trí từ cấu hình công ty. Mở lại Map Test để thử lại."; }
        finally { _loadingDepot = false; }
    }
    public MapTestViewModel(IGeoApiClient apiClient, IGeoRouteSuggestionClient? suggestionClient = null)
    {
        _apiClient = apiClient;
        _suggestionClient = suggestionClient;
        SearchCommand = new AsyncRelayCommand(SearchAsync, () => !_disposed && !IsSearching && !string.IsNullOrWhiteSpace(Address));
        RetryAreaCommand = new AsyncRelayCommand(RetryAreaAsync, () => !_disposed && Preview is not null && !IsValidating);
        AddPickupCommand = ActionCommand(() => AddPoint(MapPointKind.Pickup), CanAddPoint);
        AddDeliveryCommand = ActionCommand(() => AddPoint(MapPointKind.Delivery), CanAddPoint);
        CancelPreviewCommand = ActionCommand(CancelPreview);
        ToggleMapPickCommand = ActionCommand(() => MapPickEnabled = !MapPickEnabled);
        DeletePointCommand = ActionCommand(() => { if (SelectedPoint is not null) DeletePoint(SelectedPoint.Id); }, HasSelectedPoint);
        MoveUpCommand = ActionCommand(() => MoveSelected(-1), HasSelectedPoint);
        MoveDownCommand = ActionCommand(() => MoveSelected(1), HasSelectedPoint);
        RenamePointCommand = ActionCommand(RenameSelected, () => HasSelectedPoint() && !string.IsNullOrWhiteSpace(EditName));
        RetryPointAreaCommand = new AsyncRelayCommand(() => SelectedPoint is null ? Task.CompletedTask : RetryPointAreaAsync(SelectedPoint.Id), () => HasSelectedPoint() && !SelectedPoint!.IsChecking);
        FocusPointCommand = ActionCommand(() => { if (SelectedPoint is not null) FocusPoint(SelectedPoint.Id); }, HasSelectedPoint);
        InitializeRoutingCommands();
        InitializeSuggestionCommands();
    }
    private AsyncRelayCommand ActionCommand(Action action, Func<bool>? enabled = null) => new(() => { action(); return Task.CompletedTask; }, () => !_disposed && (enabled?.Invoke() ?? true));
    public ObservableCollection<GeocodingCandidateDto> Candidates { get; } = [];
    public ObservableCollection<MapSessionPoint> Pickups { get; } = [];
    public ObservableCollection<MapSessionPoint> Deliveries { get; } = [];
    public IEnumerable<MapSessionPoint> Points => Pickups.Concat(Deliveries);
    private long _routeRevision, _focusRevision; private Guid? _focusId;
    private void FocusPoint(Guid id) { _focusId = id; _focusRevision++; OnPropertyChanged(nameof(MapSnapshot)); }
    private MapRenderPoint RenderPoint(MapSessionPoint p) => new(p.Id, ReferenceEquals(p, Preview) ? "Preview" : p.Label,
        p.Name, p.ProviderAddress, p.Source, p.Coordinate.Latitude!.Value, p.Coordinate.Longitude!.Value,
        p.Kind.ToString(), p.AreaText, p.Id == SelectedPoint?.Id,
        p.IsChecking ? "Checking" : p.Area.ToString(), p.AreaMessage, p.DisplayAddress);
    public MapRenderSnapshot MapSnapshot => new(MapPickEnabled, Points.Select(RenderPoint).ToArray(),
        Preview is null ? null : RenderPoint(Preview), RouteResult?.Geometry, _routeRevision, _focusId, _focusRevision, _draftRevision, _draftEditSequence, _draftKind, _draftError, _popupPointId, _popupRevision, _popupMode, _errorPointId, _pointError, _completedActionId,
        Depot: _companyDepot);
    public AsyncRelayCommand SearchCommand { get; }
    public AsyncRelayCommand RetryAreaCommand { get; }
    public AsyncRelayCommand AddPickupCommand { get; }
    public AsyncRelayCommand AddDeliveryCommand { get; }
    public AsyncRelayCommand CancelPreviewCommand { get; }
    public AsyncRelayCommand ToggleMapPickCommand { get; }
    public AsyncRelayCommand DeletePointCommand { get; }
    public AsyncRelayCommand MoveUpCommand { get; }
    public AsyncRelayCommand MoveDownCommand { get; }
    public AsyncRelayCommand RenamePointCommand { get; }
    public AsyncRelayCommand RetryPointAreaCommand { get; }
    public AsyncRelayCommand FocusPointCommand { get; }
    public Task PendingAreaValidation { get; private set; } = Task.CompletedTask;
    private GeoSearchTiming? _searchTiming;
    private long _searchRenderVersion;
    private double? _searchDisplayMilliseconds;
    private string? _searchFailureDiagnostics;
    public long SearchRenderVersion => _searchRenderVersion;
    public string SearchTimingText => _searchFailureDiagnostics ?? (_searchTiming is null ? "Chưa có số đo tìm kiếm." :
        FormattableString.Invariant($"WPF → API: {_searchTiming.HttpMilliseconds:0.##} ms | Photon: ") +
        (_searchTiming.PhotonMilliseconds is double photon ? FormattableString.Invariant($"{photon:0.##} ms") : "không gọi/chưa có số đo") +
        $" | Cache: {_searchTiming.CacheStatus} | Response → danh sách: " +
        (_searchDisplayMilliseconds is double display ? FormattableString.Invariant($"{display:0.##} ms") : "chờ frame hiển thị"));
    public void MarkSearchRendered(long version)
    {
        if (_disposed || version != _searchRenderVersion || _searchTiming is null || _searchDisplayMilliseconds is not null) return;
        _searchDisplayMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(_searchTiming.ResponseTimestamp).TotalMilliseconds;
        OnPropertyChanged(nameof(SearchTimingText));
    }
    public string Address
    {
        get => _address;
        set
        {
            if (_disposed || !SetProperty(ref _address, value)) return;
            if (string.IsNullOrWhiteSpace(value))
            {
                CancelSearch();
                _selectedResult = null; OnPropertyChanged(nameof(SelectedResult));
                if (Preview?.Source == "Tìm địa chỉ") ClearPreview();
                Candidates.Clear(); SearchMessage = "";
            }
            SearchCommand.NotifyCanExecuteChanged();
        }
    }
    public bool IsSearching { get => _isSearching; private set { if (SetProperty(ref _isSearching, value)) { OnPropertyChanged(nameof(SearchButtonText)); NotifyCommands(); } } }
    public string SearchButtonText => IsSearching ? "Đang tìm…" : "Tìm địa chỉ";
    public string SearchMessage { get => _searchMessage; private set => SetProperty(ref _searchMessage, value); }
    public string CollectionMessage { get => _collectionMessage; private set => SetProperty(ref _collectionMessage, value); }
    public MapSessionPoint? Preview => _preview;
    public string PreviewSource => Preview?.Source ?? "Chưa chọn điểm xem trước";
    public string PreviewName { get => _previewName; set { if (SetProperty(ref _previewName, value)) { if (Preview is not null) Preview.Name = value; NotifyCommands(); } } }
    public string SelectedAddress => Preview?.ProviderAddress ?? "";
    public string SelectedCoordinateText => Preview?.CoordinateText ?? "";
    public bool IsValidating => Preview?.IsChecking == true;
    public ServiceAreaState AreaState => Preview is null ? ServiceAreaState.None : IsValidating ? ServiceAreaState.Checking : Preview.Area;
    public string AreaStatusText => Preview?.AreaText ?? "Chưa chọn điểm";
    public string AreaMessage => Preview?.AreaMessage ?? "";
    public bool MapPickEnabled { get => _mapPickEnabled; set { if (_disposed) return; if (SetProperty(ref _mapPickEnabled, value)) { OnPropertyChanged(nameof(MapPickText)); OnPropertyChanged(nameof(MapSnapshot)); } } }
    public string MapPickText => MapPickEnabled ? "Đang bật chọn điểm trên bản đồ" : "Chọn điểm trên bản đồ";
    public string EditName { get => _editName; set { if (SetProperty(ref _editName, value)) RenamePointCommand.NotifyCanExecuteChanged(); } }
    public MapSessionPoint? SelectedPoint
    {
        get => _selectedPoint;
        set { if (_disposed || (value is not null && !Points.Contains(value)) || ReferenceEquals(value, _selectedPoint)) return; var old = _selectedPoint; if (SetProperty(ref _selectedPoint, value)) { if (old is not null) old.IsSelected = false; if (value is not null) value.IsSelected = true; EditName = value?.Name ?? ""; NotifyCommands(); NotifyRoutingCommands(); OnPropertyChanged(nameof(MapSnapshot)); } }
    }
    public GeocodingCandidateDto? SelectedResult
    {
        get => _selectedResult;
        set
        {
            if (_disposed || !SetProperty(ref _selectedResult, value)) return;
            if (value is null) { if (Preview?.Source == "Tìm địa chỉ") ClearPreview(); }
            else { CancelSearch(); MapPickEnabled = false; NewPreview(value.DisplayName, value.Coordinate, value.DisplayName, "Tìm địa chỉ"); }
        }
    }
    public void SelectMapPoint(CoordinateDto coordinate)
    {
        if (_disposed || !MapPickEnabled || !GeoApiClient.IsValidCoordinate(coordinate)) return;
        CancelSearch(); Candidates.Clear(); _selectedResult = null; OnPropertyChanged(nameof(SelectedResult));
        NewPreview("", coordinate, null, "Chọn trên bản đồ");
    }
    private void NewPreview(string name, CoordinateDto coordinate, string? providerAddress, string source)
    {
        ClearPreview(); if (!GeoApiClient.IsValidCoordinate(coordinate)) { SearchMessage = "Tọa độ không hợp lệ; hãy chọn điểm khác."; return; }
        _draftRevision++; _draftEditSequence = 0; _draftKind = null; _draftError = "";
        _preview = new(name, coordinate, providerAddress, source);
        _preview.PropertyChanged += PointChanged;
        PreviewName = name; PreviewChanged(); PendingAreaValidation = ValidatePointAsync(_preview);
    }
    private void ClearPreview()
    {
        if (_preview is not null && !Points.Contains(_preview)) { CancelPointArea(_preview); _preview.PropertyChanged -= PointChanged; }
        _preview = null; _previewName = ""; OnPropertyChanged(nameof(PreviewName)); PreviewChanged();
    }
    public void CancelPreview()
    {
        if (_disposed) return;
        CancelSearch(); _selectedResult = null; OnPropertyChanged(nameof(SelectedResult)); ClearPreview(); MapPickEnabled = false;
    }
    private void PreviewChanged()
    {
        foreach (var name in new[] { nameof(Preview), nameof(PreviewSource), nameof(SelectedAddress), nameof(SelectedCoordinateText), nameof(IsValidating), nameof(AreaState), nameof(AreaStatusText), nameof(AreaMessage), nameof(MapSnapshot) }) OnPropertyChanged(name);
        NotifyCommands();
    }
    private void CancelSearch() { _searchVersion++; _searchCancellation?.Cancel(); IsSearching = false; }
    public async Task SearchAsync()
    {
        if (_disposed || IsSearching) return;
        var address = Address.Trim();
        if (address.Length is 0 or > 1000) { SearchMessage = "Nhập địa chỉ có nội dung, tối đa 1000 ký tự."; return; }
        CancelSearch(); MapPickEnabled = false;
        _selectedResult = null; OnPropertyChanged(nameof(SelectedResult)); ClearPreview(); Candidates.Clear();
        var version = _searchVersion;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _searchCancellation = cancellation; IsSearching = true; SearchMessage = "Đang tìm địa chỉ…";
        _searchFailureDiagnostics = null; _searchTiming = null; _searchDisplayMilliseconds = null; OnPropertyChanged(nameof(SearchTimingText));
        bool Current() => !_disposed && version == _searchVersion;
        try
        {
            GeocodeResponse result; GeoSearchTiming? timing = null;
            if (_apiClient is IMeasuredGeocodingClient measured)
            {
                var response = await measured.GeocodeMeasuredAsync(new() { Address = address }, cancellation.Token);
                result = response.Response; timing = response.Timing;
            }
            else result = await _apiClient.GeocodeAsync(new() { Address = address }, cancellation.Token);
            if (!Current()) return;
            foreach (var item in result.Candidates) Candidates.Add(item);
            SearchMessage = Candidates.Count == 0 ? "Không tìm thấy địa chỉ. Có thể bật Chọn điểm trên bản đồ." : $"Có {Candidates.Count} kết quả. Hãy chọn đúng địa chỉ trong danh sách.";
            _searchTiming = timing; _searchRenderVersion = version;
            OnPropertyChanged(nameof(SearchTimingText)); OnPropertyChanged(nameof(SearchRenderVersion));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (GeoApiException e)
        {
            if (Current())
            {
                SearchMessage = e.Failure == GeoApiFailure.Timeout && e.StatusCode is not null
                    ? "Dịch vụ tìm địa chỉ phản hồi quá lâu. Có thể thử lại hoặc dùng ghim để chọn trên bản đồ."
                    : e.Message;
                _searchFailureDiagnostics = "Tìm kiếm thất bại: " + e.Failure + " | WPF → API: " +
                    (e.ElapsedMilliseconds is double elapsed ? FormattableString.Invariant($"{elapsed:0.##} ms") : "chưa có số đo") +
                    " | " + (e.StatusCode is not null ? $"HTTP {(int)e.StatusCode}; API đã trả phản hồi lỗi" : "không nhận được HTTP response") +
                    " | Photon/Cache: chưa có số đo cho request lỗi; không hiện danh sách.";
                OnPropertyChanged(nameof(SearchTimingText));
            }
        }
        catch (Exception) { if (Current()) SearchMessage = "Không tìm được địa chỉ lúc này. Có thể chọn trên bản đồ."; }
        finally { if (Current()) IsSearching = false; if (ReferenceEquals(_searchCancellation, cancellation)) _searchCancellation = null; }
    }
    public Task RetryAreaAsync() => _disposed || Preview is null || Preview.IsChecking ? Task.CompletedTask : PendingAreaValidation = ValidatePointAsync(Preview);
    public Task RetryPointAreaAsync(Guid id)
    {
        var point = Points.FirstOrDefault(p => p.Id == id);
        return _disposed || point is null || point.IsChecking ? Task.CompletedTask : ValidatePointAsync(point);
    }
    private void CancelPointArea(MapSessionPoint point) { if (_areaRequests.Remove(point.Id, out var old)) old.Cancel(); }
    private async Task ValidatePointAsync(MapSessionPoint point)
    {
        if (!GeoApiClient.IsValidCoordinate(point.Coordinate)) { point.Area = ServiceAreaState.Unverified; point.AreaMessage = "Tọa độ không hợp lệ."; return; }
        CancelPointArea(point);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _areaRequests[point.Id] = cancellation;
        point.IsChecking = true; point.Area = ServiceAreaState.Unverified; point.AreaMessage = "";
        bool Current() => !_disposed && (ReferenceEquals(point, Preview) || Points.Contains(point)) && _areaRequests.TryGetValue(point.Id, out var current) && ReferenceEquals(current, cancellation);
        try
        {
            var result = await _apiClient.ValidateServiceAreaAsync(point.Coordinate, cancellation.Token);
            if (!Current()) return;
            if (!GeoApiClient.IsValidCoordinate(result.Coordinate) || !GeoApiClient.SameCoordinate(result.Coordinate, point.Coordinate)) throw new GeoApiException(GeoApiFailure.InvalidResponse);
            point.Area = result.IsInServiceArea switch { true => ServiceAreaState.Inside, false => ServiceAreaState.Outside, null => ServiceAreaState.Unverified };
            point.AreaMessage = point.Area == ServiceAreaState.Inside ? "Trong vùng thử nghiệm snapshot 2020." : point.Area == ServiceAreaState.Outside ? "Ngoài vùng thử nghiệm snapshot 2020; vẫn được thêm." : "Chưa xác minh; vẫn được thêm với cảnh báo.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (GeoApiException e) { if (Current()) { point.Area = ServiceAreaState.Unverified; point.AreaMessage = e.Message; } }
        catch (Exception) { if (Current()) { point.Area = ServiceAreaState.Unverified; point.AreaMessage = "Không kiểm tra được vùng lúc này. Có thể thử lại."; } }
        finally { if (Current()) point.IsChecking = false; if (_areaRequests.TryGetValue(point.Id, out var current) && ReferenceEquals(current, cancellation)) _areaRequests.Remove(point.Id); }
    }
    private void PointChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_disposed) return;
        if (args.PropertyName == nameof(MapSessionPoint.Kind) && sender is MapSessionPoint changed && Points.Contains(changed)) InvalidateRouteForCollectionChange();
        if (ReferenceEquals(sender, Preview)) PreviewChanged();
        OnPropertyChanged(nameof(RouteWarnings));
        OnPropertyChanged(nameof(RouteLegRows));
        NotifyCommands(); OnPropertyChanged(nameof(MapSnapshot));
    }
    private bool CanAddPoint() => Preview is not null && GeoApiClient.IsValidCoordinate(Preview.Coordinate) && !string.IsNullOrWhiteSpace(PreviewName);
    private bool HasSelectedPoint() => SelectedPoint is not null && Points.Contains(SelectedPoint);
    public void AddPoint(MapPointKind kind)
    {
        if (_disposed || !CanAddPoint()) { CollectionMessage = "Nhập tên địa điểm và chọn tọa độ hợp lệ trước khi thêm."; return; }
        var group = kind == MapPointKind.Pickup ? Pickups : Deliveries;
        var existing = group.FirstOrDefault(p => GeoApiClient.SameCoordinate(p.Coordinate, Preview!.Coordinate));
        if (existing is not null) { SelectedPoint = existing; CollectionMessage = "Điểm cùng loại và tọa độ đã tồn tại; đã chọn dòng đó."; return; }
        InvalidateRouteForCollectionChange();
        var point = Preview!; point.Name = PreviewName.Trim(); point.Kind = kind; group.Add(point); Renumber(); SelectedPoint = point;
        _selectedResult = null; OnPropertyChanged(nameof(SelectedResult)); ClearPreview(); MapPickEnabled = false;
        CollectionMessage = point.Area == ServiceAreaState.Inside && !point.IsChecking ? "Đã thêm điểm." : "Đã thêm điểm; lưu ý trạng thái vùng.";
    }
    public void DeletePoint(Guid id)
    {
        if (_disposed) return;
        var point = Points.FirstOrDefault(p => p.Id == id); if (point is null) return;
        CancelPointArea(point); point.PropertyChanged -= PointChanged;
        Pickups.Remove(point); Deliveries.Remove(point);
        InvalidateRouteForCollectionChange(); if (ReferenceEquals(point, SelectedPoint)) SelectedPoint = null;
        Renumber(); NotifyCommands(); OnPropertyChanged(nameof(MapSnapshot));
    }
    private void MoveSelected(int delta)
    {
        if (_disposed || SelectedPoint is null) return;
        var group = SelectedPoint.Kind == MapPointKind.Pickup ? Pickups : Deliveries;
        var index = group.IndexOf(SelectedPoint); var next = index + delta;
        if (next >= 0 && next < group.Count) { InvalidateRouteForCollectionChange(); group.Move(index, next); Renumber(); }
    }
    private void Renumber()
    {
        for (var i = 0; i < Pickups.Count; i++) Pickups[i].Order = i + 1;
        for (var i = 0; i < Deliveries.Count; i++) Deliveries[i].Order = i + 1;
        OnPropertyChanged(nameof(RouteOrder)); NotifyRoutingCommands();
        foreach (var property in new[] { nameof(PickupTitle), nameof(DeliveryTitle), nameof(HasPickups), nameof(HasDeliveries) }) OnPropertyChanged(property);
        OnPropertyChanged(nameof(MapSnapshot));
    }
    public void RenameSelected()
    {
        if (_disposed || !HasSelectedPoint() || string.IsNullOrWhiteSpace(EditName)) return;
        SelectedPoint!.Name = EditName.Trim();
    }
    private void NotifyCommands()
    {
        foreach (var command in new[] { SearchCommand, RetryAreaCommand, AddPickupCommand, AddDeliveryCommand, DeletePointCommand, MoveUpCommand, MoveDownCommand, RenamePointCommand, RetryPointAreaCommand, FocusPointCommand }) command?.NotifyCanExecuteChanged();
    }
    public void Dispose()
    {
        if (_disposed) return;
        DismissSuggestion(); _disposed = true; CancelRouting(); CancelSearch(); _lifetime.Cancel();
        foreach (var point in Points.Append(Preview).OfType<MapSessionPoint>().Distinct()) point.PropertyChanged -= PointChanged;
        _areaRequests.Clear(); Pickups.Clear(); Deliveries.Clear(); Candidates.Clear(); _preview = null; _selectedResult = null; _selectedPoint = null;
        _lifetime.Dispose(); NotifyCommands(); NotifyRoutingCommands();
    }
}
