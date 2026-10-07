using System.Text.Json;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;

namespace Logistics.UnitTests.Geospatial;

public class MapPointCollectionTests
{
    private static GeocodingCandidateDto A => MapTestViewModelTests.BenThanh;
    private static GeocodingCandidateDto B => MapTestViewModelTests.DiAn;
    private static void Add(MapTestViewModel vm, GeocodingCandidateDto point, MapPointKind kind)
    { vm.SelectedResult = point; vm.AddPoint(kind); }

    [Theory]
    [InlineData("https://logistics-map.test/index.html", "{\"type\":\"map-click\",\"latitude\":10.77,\"longitude\":106.69}", true)]
    [InlineData("https://evil.test/index.html", "{\"type\":\"map-click\",\"latitude\":10,\"longitude\":106}", false)]
    [InlineData("https://logistics-map.test/other.html", "{\"type\":\"map-click\",\"latitude\":10,\"longitude\":106}", false)]
    [InlineData("https://logistics-map.test/index.html", "{\"type\":\"map-click\",\"latitude\":91,\"longitude\":106}", false)]
    [InlineData("https://logistics-map.test/index.html", "{\"type\":\"map-click\",\"latitude\":10,\"longitude\":181}", false)]
    [InlineData("https://logistics-map.test/index.html", "{\"type\":\"map-click\",\"latitude\":\"10\",\"longitude\":106}", false)]
    [InlineData("https://logistics-map.test/index.html", "{\"type\":\"map-click\",\"latitude\":1e309,\"longitude\":106}", false)]
    [InlineData("https://logistics-map.test/index.html", "{\"type\":\"unknown\",\"latitude\":10,\"longitude\":106}", false)]
    [InlineData("https://logistics-map.test/index.html", "{\"type\":7}", false)]
    [InlineData("https://logistics-map.test/index.html", "[]", false)]
    [InlineData("https://logistics-map.test/index.html", "{", false)]
    public void InteractionMessagesValidateOriginSchemaAndCoordinates(string source, string json, bool valid)
    {
        Assert.Equal(valid, MapInteractionMessage.TryParse(source, json, out var coordinate, out _));
        if (valid) Assert.True(GeoApiClient.IsValidCoordinate(coordinate!));
    }

    [Fact]
    public void PointSelectionUsesStableIdAndIgnoresInvalidId()
    {
        var id = Guid.NewGuid();
        Assert.True(MapInteractionMessage.TryParse(MapTileOptions.Origin + "/index.html", JsonSerializer.Serialize(new { type = "point-selected", id }), out var coordinate, out var parsed));
        Assert.Equal(id, parsed); Assert.Null(coordinate);
        Assert.False(MapInteractionMessage.TryParse(MapTileOptions.Origin + "/index.html", "{\"type\":\"point-selected\",\"id\":\"L1\"}", out _, out _));
    }

    [Fact]
    public async Task ManualPreviewRequiresNameNeverGeocodesAndSearchPreservesCollection()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api);
        vm.SelectMapPoint(A.Coordinate); Assert.Null(vm.Preview);
        vm.MapPickEnabled = true; vm.SelectMapPoint(A.Coordinate);
        await vm.PendingAreaValidation;
        Assert.Null(vm.Preview!.ProviderAddress); Assert.Equal("Chọn trên bản đồ", vm.PreviewSource);
        vm.PreviewName = "   "; vm.AddPoint(MapPointKind.Pickup); Assert.Empty(vm.Points);
        vm.PreviewName = " Điểm lấy thử "; vm.AddPoint(MapPointKind.Pickup);
        Assert.Equal("Điểm lấy thử", vm.Pickups.Single().Name); Assert.False(vm.MapPickEnabled); Assert.Null(vm.Preview);
        Assert.Equal(0, api.SearchCalls); Assert.Equal(0, api.RouteCalls); Assert.Equal(1, api.AreaCalls);
        vm.Address = "Dĩ An"; await vm.SearchAsync();
        Assert.Single(vm.Points); Assert.Null(vm.Preview); Assert.Single(vm.Candidates);
        vm.SelectedResult = vm.Candidates[0]; vm.PreviewName = "Tên người dùng"; vm.AddPoint(MapPointKind.Delivery);
        Assert.Equal(B.DisplayName, vm.Deliveries[0].ProviderAddress); Assert.Equal("Tên người dùng", vm.Deliveries[0].Name);
    }

    [Fact]
    public void DuplicateRuleUsesExactCoordinateAndKindNotName()
    {
        using var vm = new MapTestViewModel(new Fake());
        Add(vm, A, MapPointKind.Pickup); var first = vm.Pickups[0];
        vm.AddPoint(MapPointKind.Pickup); Assert.Single(vm.Pickups);
        Add(vm, A with { DisplayName = "Tên khác" }, MapPointKind.Pickup);
        Assert.Single(vm.Pickups); Assert.Same(first, vm.SelectedPoint);
        Add(vm, A, MapPointKind.Delivery); Assert.Single(vm.Deliveries);
        Add(vm, A with { Coordinate = new() { Latitude = A.Coordinate.Latitude + 0.00000001, Longitude = A.Coordinate.Longitude } }, MapPointKind.Pickup);
        Assert.Equal(2, vm.Pickups.Count); Assert.NotEqual(first.Id, vm.Pickups[1].Id);
    }

    [Fact]
    public async Task RenameReorderAndDeletionKeepIdsAndDoNotRerouteOrRevalidate()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api);
        Add(vm, A, MapPointKind.Pickup); var a = vm.SelectedPoint!;
        Add(vm, B, MapPointKind.Pickup); var b = vm.SelectedPoint!;
        Add(vm, A, MapPointKind.Delivery); var delivery = vm.SelectedPoint!;
        api.Route = (r, _) => Task.FromResult(MapRoutingTests.Route with { ServiceAreaChecks = r.Coordinates!.Select(p => new ServiceAreaResponse(p, true, null, "2020")).ToArray(),
            Legs = TestRouteLegs.Dto(MapRoutingTests.Route.DistanceMeters, MapRoutingTests.Route.DurationSeconds, r.Coordinates!.Count) });
        await vm.CalculateRouteAsync(); Assert.NotNull(vm.RouteResult);
        vm.SelectedPoint = b; vm.MoveUpCommand.Execute(null);
        Assert.Same(b, vm.Pickups[0]); Assert.Equal("L1", b.Label); Assert.Equal("L2", a.Label); Assert.Equal("G1", delivery.Label);
        Assert.Null(vm.RouteResult); Assert.Equal(a.Id, vm.Pickups[1].Id); Assert.Equal(b.Id, vm.Pickups[0].Id);
        vm.EditName = " Đổi tên B "; vm.RenameSelected(); Assert.Equal("Đổi tên B", b.Name);
        Assert.Null(vm.RouteResult); Assert.Equal(1, api.RouteCalls); Assert.Equal(3, api.AreaCalls);
        Assert.Equal(B.Coordinate.Latitude, b.Coordinate.Latitude);
        vm.DeletePoint(delivery.Id); Assert.Null(vm.RouteResult); Assert.Empty(vm.Deliveries);
        vm.DeletePoint(a.Id); Assert.Same(b, vm.Pickups.Single()); Assert.Null(vm.RouteResult); Assert.Empty(vm.RouteMetrics);
        Assert.Equal("L1", vm.Pickups.Single().Label);
    }

    [Fact]
    public async Task SearchAndAreaResponsesCannotOverwriteNewMapPreview()
    {
        var search = new TaskCompletionSource<GeocodeResponse>(); var area = new TaskCompletionSource<ServiceAreaResponse>();
        var api = new Fake { Search = (_, _) => search.Task, Validate = (p, _) => GeoApiClient.SameCoordinate(p, A.Coordinate) ? area.Task : Task.FromResult(new ServiceAreaResponse(p, false, null, "2020")) };
        using var vm = new MapTestViewModel(api) { Address = "old" };
        vm.SelectedResult = A; var oldArea = vm.PendingAreaValidation;
        var oldSearch = vm.SearchAsync(); var searchToken = api.SearchToken;
        vm.MapPickEnabled = true; vm.SelectMapPoint(B.Coordinate); await vm.PendingAreaValidation;
        Assert.True(searchToken.IsCancellationRequested);
        search.SetResult(new([A])); area.SetResult(new(A.Coordinate, true, null, "2020")); await Task.WhenAll(oldSearch, oldArea);
        Assert.Empty(vm.Candidates); Assert.Null(vm.SelectedResult); Assert.Equal(B.Coordinate.Latitude, vm.Preview!.Coordinate.Latitude);
        Assert.Equal(ServiceAreaState.Outside, vm.Preview.Area);
    }

    [Fact]
    public async Task AreaResultFollowsAddedIdButDeletedAndClosedPointsIgnoreLateResults()
    {
        var pending = new TaskCompletionSource<ServiceAreaResponse>(); var api = new Fake { Validate = (_, _) => pending.Task };
        using var vm = new MapTestViewModel(api);
        vm.SelectedResult = A; var task = vm.PendingAreaValidation; vm.AddPoint(MapPointKind.Pickup); var a = vm.Pickups[0];
        Assert.True(a.IsChecking); Assert.Equal(ServiceAreaState.Unverified, a.Area);
        pending.SetResult(new(A.Coordinate, false, null, "2020")); await task;
        Assert.False(a.IsChecking); Assert.Equal(ServiceAreaState.Outside, a.Area);
        pending = new(); var retry = vm.RetryPointAreaAsync(a.Id); var token = api.AreaToken;
        vm.DeletePoint(a.Id); Assert.True(token.IsCancellationRequested);
        pending.SetResult(new(A.Coordinate, true, null, "2020")); await retry;
        Assert.Empty(vm.Points); Assert.Equal(ServiceAreaState.Unverified, a.Area);
        pending = new(); vm.SelectedResult = B; task = vm.PendingAreaValidation; vm.AddPoint(MapPointKind.Delivery); var b = vm.Deliveries[0];
        vm.Dispose(); pending.SetResult(new(B.Coordinate, true, null, "2020")); await task;
        Assert.Empty(vm.Points); Assert.Equal(ServiceAreaState.Unverified, b.Area);
    }

    [Fact]
    public async Task DeletingEndpointCancelsPendingRouteAndLateResultCannotRestoreIt()
    {
        var pending = new TaskCompletionSource<RouteResponse>(); var api = new Fake { Route = (_, _) => pending.Task };
        using var vm = new MapTestViewModel(api); Add(vm, A, MapPointKind.Pickup); var id = vm.Pickups[0].Id;
        Add(vm, B, MapPointKind.Delivery); var running = vm.CalculateRouteAsync();
        vm.DeletePoint(id); Assert.True(api.RouteToken.IsCancellationRequested); Assert.False(vm.IsRouting);
        pending.SetResult(MapRoutingTests.Route); await running;
        Assert.Null(vm.RouteResult); Assert.Empty(vm.Pickups); Assert.Single(vm.Deliveries);
    }

    [Fact]
    public void BridgeSendsLatestFullSnapshotOnReadyAndReloadWithoutDuplicatePoints()
    {
        using var vm = new MapTestViewModel(new Fake()); var bridge = new MapMarkerBridge(); var messages = new List<string>();
        bridge.SetSnapshot(vm.MapSnapshot); Add(vm, A with { DisplayName = "</script><img onerror=alert(1)>" }, MapPointKind.Pickup);
        bridge.SetSnapshot(vm.MapSnapshot); Add(vm, B, MapPointKind.Delivery); bridge.SetSnapshot(vm.MapSnapshot);
        Assert.Empty(messages); bridge.SetReady(messages.Add); Assert.Single(messages);
        using var doc = JsonDocument.Parse(messages[0]); var points = doc.RootElement.GetProperty("state").GetProperty("Points");
        Assert.Equal(2, points.GetArrayLength()); Assert.Equal(vm.Pickups[0].Id.ToString(), points[0].GetProperty("Id").GetString());
        Assert.DoesNotContain("</script>", messages[0]); Assert.DoesNotContain("token", messages[0], StringComparison.OrdinalIgnoreCase);
        bridge.SetNotReady(); vm.DeletePoint(vm.Pickups[0].Id); bridge.SetSnapshot(vm.MapSnapshot); bridge.SetReady(messages.Add);
        using var reload = JsonDocument.Parse(messages[^1]); Assert.Single(reload.RootElement.GetProperty("state").GetProperty("Points").EnumerateArray());
    }

    private sealed class Fake : IGeoApiClient
    {
        public int SearchCalls, AreaCalls, RouteCalls;
        public CancellationToken SearchToken, AreaToken, RouteToken;
        public Func<GeocodeRequest, CancellationToken, Task<GeocodeResponse>> Search = (_, _) => Task.FromResult(new GeocodeResponse([B]));
        public Func<CoordinateDto, CancellationToken, Task<ServiceAreaResponse>> Validate = (p, _) => Task.FromResult(new ServiceAreaResponse(p, true, null, "2020"));
        public Func<RouteRequest, CancellationToken, Task<RouteResponse>> Route = (_, _) => Task.FromResult(MapRoutingTests.Route);
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r, CancellationToken t) { SearchCalls++; SearchToken = t; return Search(r, t); }
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto p, CancellationToken t) { AreaCalls++; AreaToken = t; return Validate(p, t); }
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r, CancellationToken t) { RouteCalls++; RouteToken = t; return Route(r, t); }
    }
}
