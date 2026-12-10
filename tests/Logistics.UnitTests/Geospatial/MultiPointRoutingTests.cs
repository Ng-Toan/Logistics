using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;

namespace Logistics.UnitTests.Geospatial;

public class MultiPointRoutingTests
{
    private static GeocodingCandidateDto Candidate(int i) => new($"Điểm thử {i}", new() { Latitude = 10.77 + i * .001, Longitude = 106.69 + i * .001 }, null, null);
    private static void Add(MapTestViewModel vm, int i, MapPointKind kind) { vm.SelectedResult = Candidate(i); vm.AddPoint(kind); }
    private static void Four(MapTestViewModel vm) { Add(vm, 3, MapPointKind.Delivery); Add(vm, 1, MapPointKind.Pickup); Add(vm, 4, MapPointKind.Delivery); Add(vm, 2, MapPointKind.Pickup); }
    private static RouteResponse Result(RouteRequest request) => new(1500, 120,
        new("LineString", [[106.69, 10.77], [106.70, 10.78]]),
        request.Coordinates!.Select((p, i) => new ServiceAreaResponse(p, i % 3 == 0 ? true : i % 3 == 1 ? false : null, null, "2020")).ToArray())
        { Legs = TestRouteLegs.Dto(1500, 120, request.Coordinates!.Count) };

    [Fact]
    public async Task AllPointsAreSentOnceInGroupOrderAndAllChecksReachStableIds()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api); Four(vm);
        var ids = vm.Points.Select(p => p.Id).ToArray();
        await vm.CalculateRouteAsync();
        Assert.Equal(1, api.RouteCalls); Assert.Equal("L1 → L2 → G1 → G2", vm.RouteOrder);
        Assert.Equal(new[] { 1, 2, 3, 4 }.Select(i => Candidate(i).Coordinate.Latitude), api.Request!.Coordinates!.Select(p => p.Latitude));
        Assert.Equal(ids, vm.Points.Select(p => p.Id));
        Assert.Equal(new[] { ServiceAreaState.Inside, ServiceAreaState.Outside, ServiceAreaState.Unverified, ServiceAreaState.Inside }, vm.Points.Select(p => p.Area));
        Assert.All(vm.Points, p => Assert.False(p.IsChecking));
        Assert.Equal("1.5 km · 2 phút · Chỉ lấy/giao, chưa gồm từ Kho", vm.RouteMetrics);
        Assert.Contains("1 điểm ngoài vùng; 1 điểm chưa xác minh", vm.RouteWarnings);
    }

    [Theory]
    [InlineData("add", false)] [InlineData("delete", false)] [InlineData("reorder", false)]
    [InlineData("add", true)] [InlineData("delete", true)] [InlineData("reorder", true)]
    public async Task CollectionMutationCancelsSnapshotAndLateResultOrErrorCannotReplaceNewRoute(string mutation, bool error)
    {
        var pending = new TaskCompletionSource<RouteResponse>();
        var api = new Fake { Route = (_, _) => pending.Task }; using var vm = new MapTestViewModel(api); Four(vm);
        var old = vm.CalculateRouteAsync(); var token = api.RouteToken; var oldRequest = api.Request!;
        await vm.CalculateRouteAsync(); Assert.Equal(1, api.RouteCalls);
        if (mutation == "add") Add(vm, 5, MapPointKind.Delivery);
        else if (mutation == "delete") vm.DeletePoint(vm.Pickups[1].Id);
        else { vm.SelectedPoint = vm.Pickups[1]; vm.MoveUpCommand.Execute(null); }
        Assert.True(token.IsCancellationRequested); Assert.Null(vm.RouteResult); Assert.False(vm.IsRouting);
        api.Route = (r, _) => Task.FromResult(Result(r)); await vm.CalculateRouteAsync(); var current = vm.RouteResult;
        var message = vm.RoutingMessage;
        if (error) pending.SetException(new GeoApiException(GeoApiFailure.Provider)); else pending.SetResult(Result(oldRequest));
        await old;
        Assert.Same(current, vm.RouteResult); Assert.Equal(message, vm.RoutingMessage); Assert.False(vm.IsRouting);
    }

    [Fact]
    public async Task RenameFocusAreaAndUnsavedDraftKeepRouteButAddingPointClearsIt()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api); Four(vm); await vm.CalculateRouteAsync();
        var route = vm.RouteResult; var revision = vm.MapSnapshot.RouteRevision;
        vm.OpenPoint(vm.Pickups[0].Id); vm.EditName = "Tên mới"; vm.RenameSelected();
        await vm.RetryPointAreaAsync(vm.Pickups[0].Id);
        vm.MapPickEnabled = true; vm.SelectMapPoint(Candidate(5).Coordinate);
        await vm.PendingAreaValidation;
        Assert.Same(route, vm.RouteResult); Assert.Equal(revision, vm.MapSnapshot.RouteRevision); Assert.Equal(1, api.RouteCalls);
        vm.PreviewName = "Điểm mới"; vm.AddPoint(MapPointKind.Delivery); Assert.Null(vm.RouteResult); Assert.Empty(vm.RouteMetrics);
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task MissingGroupAndOverLimitDoNotSend(bool pickup)
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api);
        Add(vm, 1, pickup ? MapPointKind.Pickup : MapPointKind.Delivery); await vm.CalculateRouteAsync();
        Assert.Contains("ít nhất một", vm.RoutingMessage); Assert.Equal(0, api.RouteCalls);
        for (var i = 2; i <= GeoApiClient.MaxRoutePoints + 1; i++) Add(vm, i, pickup ? MapPointKind.Delivery : MapPointKind.Pickup);
        await vm.CalculateRouteAsync(); Assert.Contains("500", vm.RoutingMessage); Assert.Equal(0, api.RouteCalls); Assert.Equal(501, vm.Points.Count());
    }

    [Fact]
    public async Task DuplicateVisitsAreNotCollapsedAndMissingDuplicateCheckIsRejected()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api);
        Add(vm, 1, MapPointKind.Pickup); Add(vm, 2, MapPointKind.Pickup); Add(vm, 1, MapPointKind.Delivery);
        await vm.CalculateRouteAsync(); Assert.NotNull(vm.RouteResult); Assert.Equal(3, api.Request!.Coordinates!.Count);
        Assert.NotEqual(vm.Pickups[0].Id, vm.Deliveries[0].Id);
        Assert.Equal(Candidate(1).Coordinate.Latitude, api.Request.Coordinates[2].Latitude);
        Assert.Equal(ServiceAreaState.Unverified, vm.Deliveries[0].Area);
        api.Route = (r, _) => Task.FromResult(Result(r) with { ServiceAreaChecks = Result(r).ServiceAreaChecks.Take(2).ToArray() });
        await vm.CalculateRouteAsync(); Assert.Null(vm.RouteResult); Assert.Equal(3, vm.Points.Count());
        Assert.Contains("không hợp lệ", vm.RoutingMessage);
    }

    [Fact]
    public async Task AllSameCoordinatesDoNotCallAndClearPreservesPointIds()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api);
        Add(vm, 1, MapPointKind.Pickup); Add(vm, 1, MapPointKind.Delivery); await vm.CalculateRouteAsync();
        Assert.Equal(0, api.RouteCalls); Assert.Contains("không có quãng đường", vm.RoutingMessage);
        Add(vm, 2, MapPointKind.Delivery); await vm.CalculateRouteAsync(); var ids = vm.Points.Select(p => p.Id).ToArray();
        Assert.NotNull(vm.RouteResult); vm.ClearRoute(); Assert.Null(vm.RouteResult); Assert.Equal(ids, vm.Points.Select(p => p.Id));
        await vm.CalculateRouteAsync(); Assert.NotNull(vm.RouteResult);
    }

    [Theory] [InlineData("")] [InlineData(" \t ")]
    public async Task EmptySearchClearsImmediatelyAndRejectsLateResponseAndError(string empty)
    {
        foreach (var fail in new[] { false, true })
        {
            var pending = new TaskCompletionSource<GeocodeResponse>(); var api = new Fake { Search = (_, _) => pending.Task };
            using var vm = new MapTestViewModel(api) { Address = "Địa điểm công cộng" };
            var running = vm.SearchAsync(); var token = api.SearchToken;
            vm.Address = empty; Assert.True(token.IsCancellationRequested); Assert.False(vm.IsSearching);
            Assert.Empty(vm.Candidates); Assert.Null(vm.SelectedResult); Assert.Empty(vm.SearchMessage);
            if (fail) pending.SetException(new GeoApiException(GeoApiFailure.Provider)); else pending.SetResult(new([Candidate(1)]));
            await running; Assert.Empty(vm.Candidates); Assert.Empty(vm.SearchMessage); Assert.Equal(1, api.SearchCalls);
        }
    }

    [Fact]
    public async Task ClearSearchDiscardsOnlySearchDraftAndAreaEvenWithLateAreaResponse()
    {
        var pending = new TaskCompletionSource<ServiceAreaResponse>(); var api = new Fake { Area = (_, _) => pending.Task };
        using var vm = new MapTestViewModel(api) { Address = "Tìm thử" };
        await vm.SearchAsync(); vm.SelectedResult = vm.Candidates[0]; var area = vm.PendingAreaValidation; var token = api.AreaToken;
        vm.Address = ""; Assert.True(token.IsCancellationRequested); Assert.Null(vm.Preview); Assert.Null(vm.SelectedResult); Assert.Empty(vm.Candidates);
        pending.SetResult(new(Candidate(1).Coordinate, true, null, "2020")); await area; Assert.Null(vm.Preview);
    }

    [Fact]
    public async Task ClearSearchKeepsManualDraftPendingAreaAndExistingRouteAndNeverGeocodesOnTyping()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api); Four(vm); await vm.CalculateRouteAsync(); var route = vm.RouteResult;
        var pending = new TaskCompletionSource<ServiceAreaResponse>(); api.Area = (_, _) => pending.Task;
        vm.MapPickEnabled = true; vm.SelectMapPoint(Candidate(6).Coordinate); vm.PreviewName = "Chọn tay";
        var preview = vm.Preview; var token = api.AreaToken; var area = vm.PendingAreaValidation;
        vm.Address = "abc"; vm.Address = " "; vm.SelectedResult = null;
        Assert.Same(preview, vm.Preview); Assert.False(token.IsCancellationRequested); Assert.Same(route, vm.RouteResult);
        Assert.Equal(0, api.SearchCalls); Assert.Equal(4, vm.Points.Count()); Assert.Empty(vm.Candidates);
        pending.SetResult(new(Candidate(6).Coordinate, false, null, "2020")); await area; Assert.Equal(ServiceAreaState.Outside, vm.Preview!.Area);
    }

    private sealed class Fake : IGeoApiClient
    {
        public int RouteCalls, SearchCalls; public RouteRequest? Request; public CancellationToken RouteToken, SearchToken, AreaToken;
        public Func<RouteRequest, CancellationToken, Task<RouteResponse>> Route = (r, _) => Task.FromResult(Result(r));
        public Func<GeocodeRequest, CancellationToken, Task<GeocodeResponse>> Search = (_, _) => Task.FromResult(new GeocodeResponse([Candidate(1)]));
        public Func<CoordinateDto, CancellationToken, Task<ServiceAreaResponse>> Area = (p, _) => Task.FromResult(new ServiceAreaResponse(p, true, null, "2020"));
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r, CancellationToken t) { RouteCalls++; Request = r; RouteToken = t; return Route(r, t); }
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r, CancellationToken t) { SearchCalls++; SearchToken = t; return Search(r, t); }
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto p, CancellationToken t) { AreaToken = t; return Area(p, t); }
    }
}
