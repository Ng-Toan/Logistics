using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;
using System.Net;
using System.Text.Json;

namespace Logistics.Admin.Wpf.Tests.Maps;

public class MapTestViewModelTests
{
    internal static GeocodingCandidateDto BenThanh => new("Chợ Bến Thành, Hồ Chí Minh", new() { Latitude = 10.7725301, Longitude = 106.6980365 }, "Hồ Chí Minh", "Việt Nam");
    internal static GeocodingCandidateDto DiAn => new("Chợ Dĩ An, Bình Dương", new() { Latitude = 10.9071092, Longitude = 106.7700918 }, "Dĩ An", "Việt Nam");
    private static ServiceAreaResponse Area(GeocodingCandidateDto point, bool? inside) => new(point.Coordinate, inside, null, "hcm-pre-merger-ocha2020-v1");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyInputNeverCallsApi(string input)
    {
        var api = new FakeGeoClient();
        using var model = new MapTestViewModel(api) { Address = input };
        await model.SearchAsync();
        Assert.Equal(0, api.SearchCalls);
        Assert.False(model.SearchCommand.CanExecute(null));
    }

    [Fact]
    public async Task EmptyResultsAndMultipleResultsDoNotSelectFirstPoint()
    {
        var api = new FakeGeoClient();
        using var model = new MapTestViewModel(api) { Address = " Chợ Bến Thành " };
        await model.SearchAsync();
        Assert.Contains("Không tìm thấy", model.SearchMessage);
        api.Search = (_, _) => Task.FromResult(new GeocodeResponse([BenThanh, DiAn]));
        await model.SearchAsync();
        Assert.Equal("Chợ Bến Thành", api.LastAddress);
        Assert.Equal(2, model.Candidates.Count);
        Assert.Null(model.SelectedResult);
        Assert.Equal(0, api.AreaCalls);
    }

    [Theory]
    [InlineData(true, ServiceAreaState.Inside)]
    [InlineData(false, ServiceAreaState.Outside)]
    [InlineData(null, ServiceAreaState.Unverified)]
    public async Task SelectionRetainedForEveryAreaState(bool? inside, ServiceAreaState expected)
    {
        var api = new FakeGeoClient { Validate = (point, _) => Task.FromResult(new ServiceAreaResponse(point, inside, null, "test-version")) };
        using var model = new MapTestViewModel(api);
        model.SelectedResult = BenThanh;
        await model.PendingAreaValidation;
        Assert.Equal(expected, model.AreaState);
        Assert.Equal(BenThanh.DisplayName, model.SelectedAddress);
        Assert.Contains("Latitude: 10.7725301", model.SelectedCoordinateText);
        Assert.Contains("Longitude: 106.6980365", model.SelectedCoordinateText);
        Assert.True(model.RetryAreaCommand.CanExecute(null));
    }

    [Fact]
    public async Task FailedAreaValidationKeepsSelectionAndCanRetryWithoutGeocoding()
    {
        var api = new FakeGeoClient { Validate = (_, _) => throw new GeoApiException(GeoApiFailure.ServiceAreaUnavailable, HttpStatusCode.ServiceUnavailable) };
        using var model = new MapTestViewModel(api);
        model.SelectedResult = BenThanh;
        await model.PendingAreaValidation;
        Assert.Equal(ServiceAreaState.Unverified, model.AreaState);
        Assert.NotNull(model.SelectedResult);
        Assert.Contains("ranh giới", model.AreaMessage);
        api.Validate = (_, _) => Task.FromResult(Area(BenThanh, true));
        await model.RetryAreaAsync();
        Assert.Equal(ServiceAreaState.Inside, model.AreaState);
        Assert.Equal(0, api.SearchCalls);
        Assert.Equal(2, api.AreaCalls);
    }

    [Fact]
    public async Task LateOldResponseCannotOverwriteNewSelection()
    {
        var old = new TaskCompletionSource<ServiceAreaResponse>();
        var current = new TaskCompletionSource<ServiceAreaResponse>();
        var api = new FakeGeoClient { Validate = (point, _) => point.Latitude == BenThanh.Coordinate.Latitude ? old.Task : current.Task };
        using var model = new MapTestViewModel(api);
        model.SelectedResult = BenThanh;
        var oldTask = model.PendingAreaValidation;
        var oldToken = api.LastAreaToken;
        model.SelectedResult = DiAn;
        Assert.True(oldToken.IsCancellationRequested);
        current.SetResult(Area(DiAn, false));
        await model.PendingAreaValidation;
        old.SetResult(Area(BenThanh, true)); // Fake deliberately ignores cancellation.
        await oldTask;
        Assert.Equal(DiAn.DisplayName, model.SelectedAddress);
        Assert.Equal(ServiceAreaState.Outside, model.AreaState);
        Assert.False(model.IsValidating);
    }

    [Fact]
    public async Task NewSearchClearsOldMarkerAreaAndBlocksDuplicateSearch()
    {
        var search = new TaskCompletionSource<GeocodeResponse>();
        var api = new FakeGeoClient { Search = (_, _) => search.Task };
        using var model = new MapTestViewModel(api) { Address = "địa chỉ mới" };
        var bridge = new MapMarkerBridge();
        var messages = new List<string>();
        bridge.SetReady(messages.Add);
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.MapSnapshot)) bridge.SetSnapshot(model.MapSnapshot); };
        model.SelectedResult = BenThanh;
        await model.PendingAreaValidation;
        var running = model.SearchAsync();
        await model.SearchAsync();
        Assert.Equal(1, api.SearchCalls);
        Assert.True(model.IsSearching);
        Assert.Null(model.SelectedResult);
        Assert.Equal(ServiceAreaState.None, model.AreaState);
        using (var message = JsonDocument.Parse(messages[^1])) Assert.Equal(JsonValueKind.Null, message.RootElement.GetProperty("state").GetProperty("Preview").ValueKind);
        search.SetResult(new([DiAn]));
        await running;
        Assert.Null(model.SelectedResult);
        Assert.False(model.IsSearching);
    }

    [Fact]
    public async Task ClosingCancelsSearchAndAreaAndIgnoresLateResponses()
    {
        var search = new TaskCompletionSource<GeocodeResponse>();
        var area = new TaskCompletionSource<ServiceAreaResponse>();
        var api = new FakeGeoClient { Search = (_, _) => search.Task, Validate = (_, _) => area.Task };
        var model = new MapTestViewModel(api) { Address = "Bến Thành" };
        model.SelectedResult = BenThanh;
        var areaTask = model.PendingAreaValidation;
        var areaToken = api.LastAreaToken;
        var searchTask = model.SearchAsync();
        model.Dispose();
        Assert.True(api.LastSearchToken.IsCancellationRequested);
        Assert.True(areaToken.IsCancellationRequested);
        search.SetResult(new([BenThanh]));
        area.SetResult(Area(BenThanh, true));
        await Task.WhenAll(searchTask, areaTask);
        Assert.Empty(model.Candidates);
        Assert.Null(model.SelectedResult);
        Assert.Equal(ServiceAreaState.None, model.AreaState);
    }

    [Theory]
    [InlineData(GeoApiFailure.SessionExpired)]
    [InlineData(GeoApiFailure.Forbidden)]
    [InlineData(GeoApiFailure.Connection)]
    [InlineData(GeoApiFailure.Timeout)]
    [InlineData(GeoApiFailure.Provider)]
    public async Task SearchErrorsAreVisibleAndSearchBecomesAvailableAgain(GeoApiFailure failure)
    {
        var api = new FakeGeoClient { Search = (_, _) => throw new GeoApiException(failure) };
        using var model = new MapTestViewModel(api) { Address = "Bến Thành" };
        await model.SearchAsync();
        Assert.Equal(new GeoApiException(failure).Message, model.SearchMessage);
        Assert.Empty(model.Candidates);
        Assert.False(model.IsSearching);
        Assert.True(model.SearchCommand.CanExecute(null));
    }

    [Fact]
    public void BridgeKeepsLatestPendingSelectionAndUsesJsonWithoutAuthenticationData()
    {
        var bridge = new MapMarkerBridge();
        var messages = new List<string>();
        using var model = new MapTestViewModel(new FakeGeoClient()); model.SelectedResult = BenThanh; bridge.SetSnapshot(model.MapSnapshot);
        var malicious = DiAn with { DisplayName = "</script><img src=x onerror=alert(1)> Tiếng Việt" };
        model.SelectedResult = malicious; bridge.SetSnapshot(model.MapSnapshot);
        Assert.Empty(messages);
        bridge.SetReady(messages.Add);
        Assert.Single(messages);
        Assert.DoesNotContain("</script>", messages[0]);
        Assert.DoesNotContain("token", messages[0], StringComparison.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(messages[0]);
        var point = document.RootElement.GetProperty("state").GetProperty("Preview");
        Assert.Equal(malicious.DisplayName, point.GetProperty("Address").GetString());
        Assert.Equal(10.9071092, point.GetProperty("Latitude").GetDouble());
        Assert.Equal(106.7700918, point.GetProperty("Longitude").GetDouble());
        bridge.SetNotReady();
        model.CancelPreview(); bridge.SetSnapshot(model.MapSnapshot);
        bridge.SetReady(messages.Add);
        using var clear = JsonDocument.Parse(messages[^1]);
        Assert.Equal(JsonValueKind.Null, clear.RootElement.GetProperty("state").GetProperty("Preview").ValueKind);
    }

    [Fact]
    public async Task FailedSearchDiagnosticsDistinguishApiErrorResponseFromClientTimeoutWithoutQuery()
    {
        var api = new FakeGeoClient { Search = (_, _) => throw new GeoApiException(GeoApiFailure.Timeout, HttpStatusCode.GatewayTimeout) { ElapsedMilliseconds = 15010 } };
        using var model = new MapTestViewModel(api) { Address = "Truy vấn không được đưa vào diagnostics" };
        await model.SearchAsync();
        Assert.Contains("HTTP 504", model.SearchTimingText); Assert.Contains("15010", model.SearchTimingText);
        Assert.Contains("API đã trả phản hồi lỗi", model.SearchTimingText); Assert.DoesNotContain(model.Address, model.SearchTimingText);
        Assert.Contains("dùng ghim", model.SearchMessage); Assert.False(model.IsSearching);
        api.Search = (_, _) => throw new GeoApiException(GeoApiFailure.Timeout) { ElapsedMilliseconds = 20000 };
        await model.SearchAsync();
        Assert.DoesNotContain("HTTP 504", model.SearchTimingText); Assert.Contains("không nhận được HTTP", model.SearchTimingText);
        api.Search = (_, _) => Task.FromResult(new GeocodeResponse([])); await model.SearchAsync();
        Assert.DoesNotContain("thất bại", model.SearchTimingText);
    }
    private sealed class FakeGeoClient : IGeoApiClient
    {
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest request, CancellationToken token) => throw new NotSupportedException();
        public int SearchCalls, AreaCalls;
        public string? LastAddress;
        public CancellationToken LastSearchToken, LastAreaToken;
        public Func<GeocodeRequest, CancellationToken, Task<GeocodeResponse>> Search = (_, _) => Task.FromResult(new GeocodeResponse([]));
        public Func<CoordinateDto, CancellationToken, Task<ServiceAreaResponse>> Validate = (point, _) => Task.FromResult(new ServiceAreaResponse(point, true, null, "test-version"));
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request, CancellationToken token)
        { SearchCalls++; LastAddress = request.Address; LastSearchToken = token; return Search(request, token); }
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto point, CancellationToken token)
        { AreaCalls++; LastAreaToken = token; return Validate(point, token); }
    }
}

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

public class MapUiInteractionTests
{
    private static MapUiAction Draft(MapTestViewModel vm, string action, string? name = null, string? kind = null, long sequence = 0) =>
        new(action, Guid.NewGuid(), vm.Preview!.Id, vm.MapSnapshot.DraftRevision, sequence, name, kind);
    [Fact]
    public async Task DraftRequiresExplicitKindAndNameThenAddsOnceAndOpensAddedPopup()
    {
        using var vm = new MapTestViewModel(new Fake());
        vm.MapPickEnabled = true; vm.SelectMapPoint(MapTestViewModelTests.BenThanh.Coordinate);
        Assert.Null(vm.MapSnapshot.DraftKind);
        await vm.HandleMapActionAsync(Draft(vm,"draft-add","   ","Pickup")); Assert.Empty(vm.Points); Assert.NotEmpty(vm.MapSnapshot.DraftError);
        await vm.HandleMapActionAsync(Draft(vm,"draft-add","Tên",null)); Assert.Empty(vm.Points);
        var add = Draft(vm,"draft-add","  Điểm mới  ","Delivery");
        await vm.HandleMapActionAsync(add); await vm.HandleMapActionAsync(add);
        var point = Assert.Single(vm.Deliveries); Assert.Equal("Điểm mới",point.Name); Assert.Null(point.ProviderAddress);
        Assert.Null(vm.Preview); Assert.False(vm.MapPickEnabled); Assert.Equal(point.Id,vm.MapSnapshot.PopupPointId);
    }
    [Fact]
    public async Task StaleRevisionOldDraftAndOutOfOrderEditsCannotMutateCurrentDraft()
    {
        using var vm = new MapTestViewModel(new Fake());
        vm.SelectedResult=MapTestViewModelTests.BenThanh;
        var old=Draft(vm,"draft-cancel"); var wrong=Draft(vm,"draft-add","Sai","Pickup") with {Revision=999};
        await vm.HandleMapActionAsync(wrong); Assert.Empty(vm.Points);
        vm.SelectedResult=MapTestViewModelTests.DiAn;
        var current=vm.Preview!.Id;
        await vm.HandleMapActionAsync(old); Assert.Equal(current,vm.Preview!.Id);
        await vm.HandleMapActionAsync(Draft(vm,"draft-update","Mới","Delivery",2));
        await vm.HandleMapActionAsync(Draft(vm,"draft-update","Cũ","Pickup",1));
        Assert.Equal("Mới",vm.PreviewName); Assert.Equal("Delivery",vm.MapSnapshot.DraftKind); Assert.Equal(2,vm.MapSnapshot.DraftEditSequence);
        await vm.HandleMapActionAsync(Draft(vm,"draft-cancel")); Assert.Null(vm.Preview);
    }
    [Fact]
    public async Task AreaCompletionPreservesDraftInputsAndAddedPointKeepsValidation()
    {
        var pending = new TaskCompletionSource<ServiceAreaResponse>(); var api=new Fake {Area=(_,_)=>pending.Task};
        using var vm = new MapTestViewModel(api); vm.SelectedResult=MapTestViewModelTests.BenThanh; var validation=vm.PendingAreaValidation;
        await vm.HandleMapActionAsync(Draft(vm,"draft-update","Đang nhập","Pickup",1)); var revision=vm.MapSnapshot.DraftRevision;
        pending.SetResult(new(MapTestViewModelTests.BenThanh.Coordinate,true,null,"2020")); await validation;
        Assert.Equal("Đang nhập",vm.MapSnapshot.Preview!.Name); Assert.Equal("Pickup",vm.MapSnapshot.DraftKind); Assert.Equal(revision,vm.MapSnapshot.DraftRevision);
        await vm.HandleMapActionAsync(Draft(vm,"draft-add","Đang nhập","Pickup")); Assert.Equal(ServiceAreaState.Inside,vm.Pickups[0].Area);
    }
    [Fact]
    public async Task PointActionsValidateIdsRenameWithoutRerouteAndDeleteCancelsRoute()
    {
        var api=new Fake(); using var vm=new MapTestViewModel(api);
        vm.SelectedResult=MapTestViewModelTests.BenThanh; vm.AddPoint(MapPointKind.Pickup); var a=vm.SelectedPoint!;
        vm.SelectedResult=MapTestViewModelTests.DiAn; vm.AddPoint(MapPointKind.Delivery); var b=vm.SelectedPoint!;
        await vm.CalculateRouteAsync(); var route=vm.RouteResult;
        await vm.HandleMapActionAsync(new("rename",Guid.NewGuid(),a.Id,Name:"  Tên mới  "));
        Assert.Equal("Tên mới",a.Name); Assert.Same(route,vm.RouteResult); Assert.Equal(1,api.RouteCalls); Assert.Equal(2,api.AreaCalls);
        Assert.Equal(MapTestViewModelTests.BenThanh.DisplayName,a.ProviderAddress);
        await vm.HandleMapActionAsync(new("rename",Guid.NewGuid(),a.Id,Name:"  ")); Assert.Equal("Tên mới",a.Name); Assert.NotEmpty(vm.MapSnapshot.PointError);
        await vm.HandleMapActionAsync(new("delete",Guid.NewGuid(),Guid.NewGuid())); Assert.Equal(2,vm.Points.Count());
        await vm.HandleMapActionAsync(new("delete",Guid.NewGuid(),a.Id)); Assert.Null(vm.RouteResult); Assert.Empty(vm.Pickups); Assert.Equal(b.Id,vm.Deliveries.Single().Id);
    }
    [Fact]
    public async Task DuplicateCoordinateAddClosesDraftAndOpeningPointDiscardsOtherDraft()
    {
        using var vm=new MapTestViewModel(new Fake());
        vm.SelectedResult=MapTestViewModelTests.BenThanh; vm.AddPoint(MapPointKind.Pickup); var id=vm.Pickups[0].Id;
        vm.SelectedResult=MapTestViewModelTests.BenThanh; await vm.HandleMapActionAsync(Draft(vm,"draft-add","Trùng","Pickup"));
        Assert.Single(vm.Pickups); Assert.Null(vm.Preview); Assert.Equal(id,vm.MapSnapshot.PopupPointId);
        vm.SelectedResult=MapTestViewModelTests.DiAn; await vm.HandleMapActionAsync(new("point-open",Guid.NewGuid(),id));
        Assert.Null(vm.Preview); Assert.Equal(id,vm.SelectedPoint!.Id);
    }
    [Fact]
    public void ParserRejectsForeignOriginBadIdsKindsTypesAndRevisions()
    {
        var id=Guid.NewGuid(); var actionId=Guid.NewGuid();
        string Json(object value)=>JsonSerializer.Serialize(value);
        var good=Json(new {type="action",action="draft-add",actionId,id,revision=1,name="Tên",kind="Pickup"});
        Assert.True(MapUiActionParser.TryParse(MapTileOptions.Origin+"/index.html",good,out _));
        Assert.False(MapUiActionParser.TryParse("https://evil.test/index.html",good,out _));
        foreach(var bad in new[] {
            Json(new {type="action",action="delete",actionId,id="L1"}),
            Json(new {type="action",action="draft-add",actionId,id,revision=0,name="Tên",kind="Pickup"}),
            Json(new {type="action",action="draft-add",actionId,id,revision=1,name="Tên",kind="Other"}),
            Json(new {type="action",action="draft-add",actionId,id,revision="1",name="Tên",kind="Pickup"}),
            Json(new {type="action",action="unknown",actionId,id}),"[]","{"})
            Assert.False(MapUiActionParser.TryParse(MapTileOptions.Origin+"/index.html",bad,out _));
    }
    private sealed class Fake : IGeoApiClient
    {
        public int AreaCalls,RouteCalls;
        public Func<CoordinateDto,CancellationToken,Task<ServiceAreaResponse>> Area=(p,_)=>Task.FromResult(new ServiceAreaResponse(p,true,null,"2020"));
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r,CancellationToken t)=>Task.FromResult(new GeocodeResponse([]));
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto p,CancellationToken t){AreaCalls++;return Area(p,t);}
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r,CancellationToken t){RouteCalls++;return Task.FromResult(MapRoutingTests.Route);}
    }
}
