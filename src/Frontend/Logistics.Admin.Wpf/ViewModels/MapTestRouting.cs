using System.Globalization;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class MapTestViewModel
{
    private RouteResponse? _routeResult;
    private CancellationTokenSource? _routingCancellation;
    private long _routingVersion;
    private bool _isRouting;
    private string _routingMessage = "Thêm ít nhất một điểm lấy và một điểm giao rồi tính tuyến.";
    public AsyncRelayCommand CalculateRouteCommand { get; private set; } = null!;
    public AsyncRelayCommand ClearRouteCommand { get; private set; } = null!;
    public string RouteOrder => Points.Any() ? string.Join(" → ", Points.Select(p => p.Label)) : "Chưa có điểm.";
    public RouteResponse? RouteResult
    {
        get => _routeResult;
        private set
        {
            if (!SetProperty(ref _routeResult, value)) return;
            if (value is null) { _routeStopSnapshot = null; _routeOrigin = null; }
            if (value is not null) _routeRevision++;
            OnPropertyChanged(nameof(MapSnapshot)); OnPropertyChanged(nameof(RouteMetrics)); OnPropertyChanged(nameof(RouteWarnings));
            OnPropertyChanged(nameof(RouteLegRows));
        }
    }
    public bool IsRouting { get => _isRouting; private set { if (SetProperty(ref _isRouting, value)) { OnPropertyChanged(nameof(RouteButtonText)); NotifyRoutingCommands(); NotifySuggestionCommands(); } } }
    public string RouteButtonText => IsRouting ? "Đang tính tuyến…" : "Tính tuyến";
    public string RoutingMessage { get => _routingMessage; private set => SetProperty(ref _routingMessage, value); }
    public string RouteMetrics => RouteResult is null ? "" : string.Create(CultureInfo.InvariantCulture,
        $"{RouteResult.DistanceMeters / 1000:0.##} km · {RouteResult.DurationSeconds / 60:0.##} phút") +
        (_routeOrigin is null ? " · Chỉ lấy/giao, chưa gồm từ Kho" : $" · Từ {_routeOrigin.Label} qua lấy/giao");
    public string RouteWarnings
    {
        get
        {
            if (RouteResult is null) return "";
            var outside = Points.Count(p => !p.IsChecking && p.Area == ServiceAreaState.Outside);
            var unknown = Points.Count(p => p.IsChecking || p.Area is not (ServiceAreaState.Inside or ServiceAreaState.Outside));
            return outside + unknown == 0 ? "" : $"Lưu ý: {outside} điểm ngoài vùng; {unknown} điểm chưa xác minh.";
        }
    }
    private void InitializeRoutingCommands()
    {
        CalculateRouteCommand = new AsyncRelayCommand(CalculateRouteAsync, () => !_disposed && !IsRouting && !IsSuggesting);
        ClearRouteCommand = new AsyncRelayCommand(() => { ClearRoute(); return Task.CompletedTask; }, () => !_disposed);
    }
    private void NotifyRoutingCommands() { CalculateRouteCommand?.NotifyCanExecuteChanged(); ClearRouteCommand?.NotifyCanExecuteChanged(); }
    private void CancelRouting() { _routingVersion++; _routingCancellation?.Cancel(); }
    private void InvalidateRouteForCollectionChange()
    {
        ClearRoute(); RoutingMessage = "Danh sách đã thay đổi. Bấm Tính tuyến để tính lại.";
        OnPropertyChanged(nameof(RouteOrder));
    }
    public void ClearRoute()
    {
        if (_disposed) return;
        DismissSuggestion();
        CancelRouting(); RouteResult = null; IsRouting = false;
        RoutingMessage = "Đã xóa tuyến; danh sách điểm được giữ nguyên.";
    }
    public async Task CalculateRouteAsync()
    {
        if (_disposed || IsRouting || IsSuggesting) return;
        DismissSuggestion(); CancelRouting();
        if (Pickups.Count == 0 || Deliveries.Count == 0) { RoutingMessage = "Cần ít nhất một điểm lấy và một điểm giao."; return; }
        // Freeze IDs/order/coordinates. Names and area updates do not invalidate this snapshot.
        var snapshot = Points.Select(p => (p.Id, Coordinate: new CoordinateDto { Latitude = p.Coordinate.Latitude, Longitude = p.Coordinate.Longitude })).ToArray();
        var stopSnapshot = CaptureStops();
        if (snapshot.Length > GeoApiClient.MaxRoutePoints) { RoutingMessage = $"Tuyến hỗ trợ tối đa {GeoApiClient.MaxRoutePoints} điểm; hiện có {snapshot.Length}."; return; }
        var coordinates = snapshot.Select(p => p.Coordinate).ToList();
        if (coordinates.Any(p => !GeoApiClient.IsValidCoordinate(p))) { RoutingMessage = "Danh sách có tọa độ không hợp lệ."; return; }
        if (coordinates.All(p => GeoApiClient.SameCoordinate(p, coordinates[0]))) { RoutingMessage = "Tất cả điểm cùng tọa độ; không có quãng đường để tính."; return; }
        var version = _routingVersion;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _routingCancellation = cancellation;
        IsRouting = true; RoutingMessage = "Đang tính tuyến qua danh sách…";
        bool Current() => !_disposed && version == _routingVersion && MatchesSnapshot(stopSnapshot);
        try
        {
            var scoped = _suggestionClient is null ? null : await _suggestionClient.SuggestAsync(new()
                { Stops = stopSnapshot.ToList(), UseCompanyDepot = true, Optimize = false }, cancellation.Token);
            var result = scoped?.OriginalRoute ?? await _apiClient.CalculateRouteAsync(new RouteRequest { Coordinates = coordinates }, cancellation.Token);
            if (!Current()) return;
            if (scoped is not null) GeoRouteSuggestionClient.Validate(scoped, stopSnapshot);
            else GeoApiClient.ValidateRouteResponse(result, coordinates);
            var checks = scoped?.OriginalAreaChecks.Select(check => check.Check).ToArray() ?? GeoApiClient.MatchRouteChecks(result, coordinates);
            for (var i = 0; i < snapshot.Length; i++)
            {
                var point = Points.Single(p => p.Id == snapshot[i].Id);
                CancelPointArea(point); point.IsChecking = false;
                point.Area = checks[i].IsInServiceArea switch { true => ServiceAreaState.Inside, false => ServiceAreaState.Outside, null => ServiceAreaState.Unverified };
                point.AreaMessage = point.Area switch { ServiceAreaState.Inside => "Trong vùng thử nghiệm snapshot 2020.", ServiceAreaState.Outside => "Ngoài vùng phục vụ; tuyến vẫn được tính.", _ => "Chưa xác minh vùng; tuyến vẫn được tính với cảnh báo." };
            }
            SetConfirmedRoute(result, stopSnapshot, scoped?.Origin); RoutingMessage = "Đã tính tuyến theo thứ tự đã đặt.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (GeoApiException exception)
        {
            if (Current())
            {
                // Auth/refresh/transport failure does not invalidate the previously confirmed route.
                if (exception.Failure is GeoApiFailure.NoRoute or GeoApiFailure.InvalidInput or GeoApiFailure.InvalidResponse) RouteResult = null;
                RoutingMessage = exception.Message;
            }
        }
        catch (Exception) { if (Current()) RoutingMessage = "Không tính được tuyến lúc này. Giữ danh sách để thử lại."; }
        finally
        {
            if (Current()) IsRouting = false;
            if (ReferenceEquals(_routingCancellation, cancellation)) _routingCancellation = null;
        }
    }
}
