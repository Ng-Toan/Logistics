using System.Collections.ObjectModel;
using System.ComponentModel;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.ViewModels;

// Uses only location/search/area operations; the form owns receipt confirmation and persistence.
public sealed class RequestMapViewModel : BaseViewModel, IDisposable
{
    private readonly RequestStopLocationRequest _request;
    private readonly IGeoApiClient _geo;
    private readonly CancellationTokenSource _lifetime;
    private readonly LinkedList<(RequestMapPoint Point, string Query, long Revision, CoordinateDto? Reverse)> _queue = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _area = [];
    private CancellationTokenSource? _search;
    private RequestMapPoint? _activeSearch, _selected;
    private bool _running, _disposed, _started, _pickEnabled, _applying, _stale;
    private string _status = "Chọn điểm để tìm địa chỉ, đặt ghim và xác nhận vị trí.";
    private long _focusRevision;
    public ObservableCollection<RequestMapPoint> Points { get; } = [];
    public Task PendingSearch { get; private set; } = Task.CompletedTask;
    public Task PendingArea { get; private set; } = Task.CompletedTask;
    public Task PendingReverse => PendingSearch;
    public RequestLocationsSelection? Result { get; private set; }
    public AsyncRelayCommand SearchCommand { get; }
    public AsyncRelayCommand PinCommand { get; }
    public AsyncRelayCommand ConfirmPointCommand { get; }
    public AsyncRelayCommand RetryAreaCommand { get; }
    public AsyncRelayCommand ApplyCommand { get; }
    public AsyncRelayCommand UsePinAddressCommand { get; }
    public AsyncRelayCommand KeepAddressCommand { get; }
    public event Action? Applied;
    public RequestMapViewModel(RequestStopLocationRequest request, IGeoApiClient geo,
        Func<RequestLocationsSelection, CancellationToken, Task<LocationSelectionOutcome>> apply,
        CancellationToken cancellationToken = default)
    {
        _request = request; _geo = geo;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (request.Stops.Any(s => s.ClientKey == Guid.Empty) || request.Stops.Select(s => s.ClientKey).Distinct().Count() != request.Stops.Count)
            throw new ArgumentException("Danh sách điểm không hợp lệ.");
        foreach (var input in request.Stops)
        {
            var point = new RequestMapPoint(input); Points.Add(point);
            point.LocationChanged += LocationChanged; point.PropertyChanged += PointChanged;
        }
        SearchCommand = new(() => { if (SelectedPoint is { } p) EnqueueSearch(p, true); return Task.CompletedTask; },
            () => CanEdit && SelectedPoint is { AddressDecisionRequired: false });
        PinCommand = new(() => { PickEnabled = !PickEnabled; return Task.CompletedTask; }, () => CanEdit && SelectedPoint is not null);
        ConfirmPointCommand = new(() => { SelectedPoint?.Confirm(); return Task.CompletedTask; },
            () => CanEdit && SelectedPoint is { IsValid: true, IsChecking: false, IsInServiceArea: not null });
        RetryAreaCommand = new(() => SelectedPoint is { } p ? CheckAreaAsync(p) : Task.CompletedTask,
            () => CanEdit && SelectedPoint is { HasCoordinate: true, IsChecking: false });
        ApplyCommand = new(() => ApplyAsync(apply), () => CanApply);
        UsePinAddressCommand = new(() => ResolveAddress(true), () => CanEdit && SelectedPoint is { CanUsePinAddress: true });
        KeepAddressCommand = new(() => ResolveAddress(false), () => CanEdit && SelectedPoint is { AddressDecisionRequired: true });
        SelectedPoint = Points.FirstOrDefault(p => p.ClientKey == request.SelectedClientKey) ?? Points.FirstOrDefault();
    }
    public bool CanEdit => !_disposed && !_applying && !_stale;
    public bool CanApply => CanEdit && Points.Count > 0 && Points.All(p => p.IsValid && p.IsConfirmed
        && !p.IsChecking && p.IsInServiceArea.HasValue);
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string ProgressText => $"{Points.Count(p=>p.IsConfirmed)} / {Points.Count} điểm đã xác nhận · Chỉ áp dụng khi mọi điểm đủ điều kiện";
    public bool PickEnabled { get => _pickEnabled; private set { if (SetProperty(ref _pickEnabled, value)) Changed(); } }
    public RequestMapPoint? SelectedPoint
    {
        get => _selected;
        set
        {
            if (_disposed || _applying || (value is not null && !Points.Contains(value))) return;
            if (SetProperty(ref _selected, value)) { _pickEnabled = false; _focusRevision++; Changed(); }
        }
    }
    public MapRenderSnapshot MapSnapshot => new(PickEnabled && CanEdit,
        Points.Where(p => p.HasCoordinate).Select(p => new MapRenderPoint(p.ClientKey, p.Label, p.Address,
            p.Address, "Yêu cầu vận chuyển", (double)p.Latitude!.Value, (double)p.Longitude!.Value,
            p.Input.StopType == "PICKUP" ? "Pickup" : "Delivery", p.AreaText, p == SelectedPoint,
            p.IsInServiceArea switch { true => "Inside", false => "Outside", null => "Unverified" },
            p.Message, p.Address)).ToArray(), null, null, 0, SelectedPoint?.ClientKey, _focusRevision,
        RequestMode: true);
    public void Start()
    {
        if (_started || _disposed) return; _started = true;
        foreach (var point in Points)
        {
            if (point.HasCoordinate) PendingArea = CheckAreaAsync(point);
            if (!point.IsConfirmed) EnqueueSearch(point, false);
        }
    }
    private void PointChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is RequestMapPoint { IsConfirmed: true } p && ReferenceEquals(_activeSearch, p)) _search?.Cancel();
        Changed();
    }
    private void LocationChanged(RequestMapPoint point)
    {
        if (_disposed) return;
        if (_activeSearch == point) _search?.Cancel();
        if (_area.Remove(point.ClientKey, out var old)) old.Cancel();
        point.IsChecking = false;
        if (point.HasCoordinate) PendingArea = CheckAreaAsync(point);
        Changed();
    }
    public void EnqueueSearch(RequestMapPoint point, bool priority)
    {
        if (!CanEdit || !Points.Contains(point) || point.AddressDecisionRequired) return;
        var query = point.Address.Trim();
        if (query.Length == 0 || query.Length > 1000)
        { point.Message = query.Length == 0 ? "Nhập địa chỉ hoặc đặt ghim và bổ sung địa chỉ." : "Địa chỉ quá dài để tìm. Có thể đặt ghim; địa chỉ được giữ nguyên."; return; }
        for (var n = _queue.First; n is not null;) { var next = n.Next; if (n.Value.Point == point) _queue.Remove(n); n = next; }
        if (priority) { _search?.Cancel(); _queue.AddFirst((point, query, point.Revision, null)); }
        else _queue.AddLast((point, query, point.Revision, null));
        if (!_running) { _running = true; PendingSearch = PumpAsync(); }
    }
    private async Task PumpAsync()
    {
        try
        {
            while (!_disposed && _queue.First is { } node)
            {
                var job = node.Value; _queue.RemoveFirst();
                if (job.Point.Revision != job.Revision || job.Point.Address.Trim() != job.Query
                    || (job.Reverse is not null && !job.Point.AddressDecisionRequired)) continue;
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _search = cancellation; _activeSearch = job.Point;
                bool Current() => !_disposed && !cancellation.IsCancellationRequested && job.Point.Revision == job.Revision
                    && job.Point.Address.Trim() == job.Query
                    && (job.Reverse is null || (job.Point.AddressDecisionRequired
                        && job.Point.Latitude == (decimal)job.Reverse.Latitude! && job.Point.Longitude == (decimal)job.Reverse.Longitude!));
                if (job.Reverse is null) job.Point.Message = "Đang tìm địa chỉ…";
                try
                {
                    if (job.Reverse is not null)
                    {
                        if (_geo is not IReverseGeoApiClient reverse)
                            throw new GeoApiException(GeoApiFailure.Provider);
                        var suggestion = await reverse.ReverseAsync(job.Reverse, cancellation.Token);
                        if (!Current()) continue;
                        job.Point.PinAddress = suggestion.Candidates.FirstOrDefault()?.DisplayName ?? "";
                        job.Point.ReverseMessage = string.IsNullOrWhiteSpace(job.Point.PinAddress)
                            ? "Không có gợi ý. Có thể giữ hoặc sửa địa chỉ thủ công."
                            : "Gợi ý tham khảo; không xác minh địa điểm.";
                        continue;
                    }
                    // Await the actual operation, even if a fake/provider ignores cancellation: at most one in flight.
                    var response = await _geo.GeocodeAsync(new() { Address = job.Query }, cancellation.Token);
                    if (!Current()) continue;
                    job.Point.Candidates.Clear();
                    foreach (var candidate in response.Candidates) job.Point.Candidates.Add(candidate);
                    job.Point.Message = response.Candidates.Count == 0 ? "Không tìm thấy. Có thể đặt lại ghim hoặc tìm lại."
                        : "Chọn kết quả gợi ý hoặc đặt lại ghim; sau đó xác nhận vị trí.";
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (GeoApiException e) { if (Current()) SetFailure(e.Message); }
                catch (Exception) { if (Current()) SetFailure("Không tìm được địa chỉ. Có thể thử lại hoặc đặt ghim."); }
                finally
                {
                    if (!_disposed && job.Reverse is not null && job.Point.Revision == job.Revision && job.Point.AddressDecisionRequired)
                    {
                        job.Point.ReverseLoading = false;
                        if (cancellation.IsCancellationRequested)
                            job.Point.ReverseMessage = "Chưa lấy được gợi ý. Có thể giữ hoặc sửa địa chỉ thủ công.";
                    }
                    if (ReferenceEquals(_search, cancellation)) { _search = null; _activeSearch = null; }
                }
                void SetFailure(string message)
                {
                    if (job.Reverse is null) job.Point.Message = message;
                    else job.Point.ReverseMessage = message + " Có thể giữ hoặc sửa địa chỉ thủ công.";
                }
            }
        }
        finally { _running = false; }
    }
    public void SelectCandidate(GeocodingCandidateDto candidate)
    {
        if (!CanEdit || SelectedPoint is not { } point || !point.Candidates.Contains(candidate)) return;
        SetPoint(point, candidate.Coordinate);
    }
    public void Pick(CoordinateDto coordinate)
    {
        if (!CanEdit || !PickEnabled || SelectedPoint is not { } point) return;
        if (!GeoApiClient.IsValidCoordinate(coordinate)) { point.Message = "Tọa độ không hợp lệ."; return; }
        var normalized = RequestMapCoordinates.Normalize(coordinate.Latitude!.Value, coordinate.Longitude!.Value);
        PickEnabled = false;
        if (point.Latitude == normalized.Latitude && point.Longitude == normalized.Longitude) return;
        SetPoint(point, coordinate);
        point.BeginAddressDecision();
        _search?.Cancel();
        var canonical = new CoordinateDto { Latitude = (double)point.Latitude!.Value, Longitude = (double)point.Longitude!.Value };
        _queue.AddFirst((point, point.Address.Trim(), point.Revision, canonical));
        if (!_running) { _running = true; PendingSearch = PumpAsync(); }
        Changed();
    }
    private Task ResolveAddress(bool useSuggestion)
    {
        if (CanEdit && SelectedPoint is { AddressDecisionRequired: true } point)
        {
            if (useSuggestion && !point.CanUsePinAddress) return Task.CompletedTask;
            if (_activeSearch == point) _search?.Cancel();
            point.ResolveAddressDecision(useSuggestion); Changed();
        }
        return Task.CompletedTask;
    }
    private void SetPoint(RequestMapPoint point, CoordinateDto coordinate)
    {
        if (!GeoApiClient.IsValidCoordinate(coordinate)) { point.Message = "Tọa độ không hợp lệ."; return; }
        point.SetCoordinate(coordinate.Latitude!.Value, coordinate.Longitude!.Value);
        _focusRevision++; Changed();
    }
    public async Task CheckAreaAsync(RequestMapPoint point)
    {
        if (_disposed || !point.HasCoordinate) return;
        if (_area.Remove(point.ClientKey, out var old)) old.Cancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _area[point.ClientKey] = cancellation; var revision = point.Revision;
        var coordinate = new CoordinateDto { Latitude = (double)point.Latitude!.Value, Longitude = (double)point.Longitude!.Value };
        point.AreaCheckFailed = false; point.IsInServiceArea = null; point.IsChecking = true;
        bool Current() => !_disposed && !cancellation.IsCancellationRequested && point.Revision == revision
            && _area.TryGetValue(point.ClientKey, out var active) && ReferenceEquals(active, cancellation);
        try
        {
            var response = await _geo.ValidateServiceAreaAsync(coordinate, cancellation.Token);
            if (!Current()) return;
            if (!GeoApiClient.SameCoordinate(response.Coordinate, coordinate)) throw new GeoApiException(GeoApiFailure.InvalidResponse);
            point.IsInServiceArea = response.IsInServiceArea;
            point.AreaCheckFailed = response.IsInServiceArea is null;
            if (response.IsInServiceArea is null) point.Message = "Chưa kiểm được vùng. Hãy kiểm tra lại trước khi áp dụng.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (GeoApiException e) { if (Current()) { point.AreaCheckFailed = true; point.Message = e.Message; } }
        catch (Exception) { if (Current()) { point.AreaCheckFailed = true; point.Message = "Chưa kiểm được vùng. Hãy thử lại."; } }
        finally
        {
            if (Current()) point.IsChecking = false;
            if (_area.TryGetValue(point.ClientKey, out var active) && ReferenceEquals(active, cancellation)) _area.Remove(point.ClientKey);
        }
    }
    public RequestLocationsSelection CaptureSelection()
    {
        if (!CanApply) throw new InvalidOperationException("Cần xác nhận mọi điểm và kiểm tra vùng.");
        return new(_request.ContextVersion, Points.Select(p => new RequestStopLocationSelection(p.ClientKey,
            p.Address.Trim(), p.Latitude!.Value, p.Longitude!.Value, _request.ContextVersion,
            p.IsConfirmed, p.IsInServiceArea)).ToArray());
    }
    public async Task ApplyAsync(Func<RequestLocationsSelection, CancellationToken, Task<LocationSelectionOutcome>> apply)
    {
        if (!CanApply) return;
        var result = CaptureSelection(); _applying = true; _search?.Cancel(); _queue.Clear(); Changed();
        Status = "Đang xác nhận các vị trí…";
        try
        {
            var outcome = await apply(result, _lifetime.Token).WaitAsync(_lifetime.Token);
            if (_disposed || _lifetime.IsCancellationRequested) return;
            if (outcome.Status == LocationSelectionStatus.Applied) { Result = result; Applied?.Invoke(); }
            else { _stale = true; Status = "Dữ liệu yêu cầu đã thay đổi. Hãy đóng và mở bản đồ lại."; }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AuthenticationApiException e) { if (!_disposed) Status = e.Message + " Chưa áp dụng vị trí nào; có thể thử lại."; }
        catch (Exception) { if (!_disposed) Status = "Chưa xác nhận được các vị trí. Dữ liệu chỉnh được giữ để thử lại; form chưa thay đổi."; }
        finally { _applying = false; if (!_disposed) Changed(); }
    }
    private void Changed()
    {
        foreach (var n in new[] { nameof(CanEdit), nameof(CanApply), nameof(MapSnapshot), nameof(PickEnabled), nameof(ProgressText) }) OnPropertyChanged(n);
        foreach (var c in new[] { SearchCommand, PinCommand, ConfirmPointCommand, RetryAreaCommand, ApplyCommand,
            UsePinAddressCommand, KeepAddressCommand }) c?.NotifyCanExecuteChanged();
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _queue.Clear(); _lifetime.Cancel();
        foreach (var point in Points) { point.LocationChanged -= LocationChanged; point.PropertyChanged -= PointChanged; }
        _area.Clear(); _lifetime.Dispose();
    }
}
