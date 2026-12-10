using System.Text.Json;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;

namespace Logistics.UnitTests.Geospatial;

public class MapRoutingTests
{
    private static GeocodingCandidateDto A => MapTestViewModelTests.BenThanh;
    private static GeocodingCandidateDto B => MapTestViewModelTests.DiAn;
    internal static RouteResponse Route => new(20950.123, 1296.789,
        new("LineString", [[106.698,10.772], [106.77,10.907]]),
        [new(B.Coordinate, false, "outside", "2020"), new(A.Coordinate, null, null, "2020")])
        { Legs = TestRouteLegs.Dto(20950.123, 1296.789, 2) };
    private static void SetPoints(MapTestViewModel model)
    { model.SelectedResult = A; model.AddPoint(MapPointKind.Pickup); model.SelectedResult = B; model.AddPoint(MapPointKind.Delivery); }

    [Fact]
    public async Task MissingOrEqualPointsDoNotCallApiAndSearchKeepsEndpoints()
    {
        var api = new Fake(); using var model = new MapTestViewModel(api);
        await model.CalculateRouteAsync(); Assert.Equal(0, api.Calls);
        Assert.True(model.CalculateRouteCommand.CanExecute(null));
        model.SelectedResult = A; model.AddPoint(MapPointKind.Pickup);
        model.SelectedResult = A; model.AddPoint(MapPointKind.Delivery);
        await model.CalculateRouteAsync(); Assert.Equal(0, api.Calls);
        Assert.Contains("cùng tọa độ", model.RoutingMessage);
        model.Address = "địa chỉ mới"; await model.SearchAsync();
        Assert.Single(model.Pickups); Assert.Single(model.Deliveries); Assert.Null(model.SelectedResult);
    }

    [Fact]
    public async Task OrderedRequestUnitsAndCoordinateMatchedChecks()
    {
        var api = new Fake(); using var model = new MapTestViewModel(api); SetPoints(model);
        await model.CalculateRouteAsync();
        Assert.Equal(A.Coordinate.Latitude, api.Request!.Coordinates![0].Latitude);
        Assert.Equal(B.Coordinate.Latitude, api.Request.Coordinates[1].Latitude);
        Assert.Equal("20.95 km · 21.61 phút · Chỉ lấy/giao, chưa gồm từ Kho", model.RouteMetrics);
        Assert.Equal(ServiceAreaState.Unverified, model.Pickups[0].Area);
        Assert.Equal(ServiceAreaState.Outside, model.Deliveries[0].Area); Assert.Contains("1 điểm ngoài vùng", model.RouteWarnings);
        Assert.NotNull(model.RouteResult);
        model.ClearRoute(); Assert.Null(model.RouteResult); Assert.Empty(model.RouteMetrics);
        Assert.Single(model.Pickups); Assert.Single(model.Deliveries);
    }

    [Theory]
    [InlineData("change")]
    [InlineData("clear")]
    [InlineData("close")]
    public async Task InvalidatedPendingResponseNeverApplies(string action)
    {
        var pending = new TaskCompletionSource<RouteResponse>();
        var api = new Fake { Calculate = (_, _) => pending.Task };
        using var model = new MapTestViewModel(api); SetPoints(model);
        var running = model.CalculateRouteAsync(); var token = api.Token;
        await model.CalculateRouteAsync(); Assert.Equal(1, api.Calls);
        if (action == "change") model.DeletePoint(model.Pickups[0].Id);
        else if (action == "clear") model.ClearRoute(); else model.Dispose();
        Assert.True(token.IsCancellationRequested);
        pending.SetResult(Route); await running;
        Assert.Null(model.RouteResult); Assert.Empty(model.RouteMetrics);
    }

    [Fact]
    public async Task RoutingErrorKeepsPointsAndClearsPreviousResult()
    {
        var api = new Fake(); using var model = new MapTestViewModel(api); SetPoints(model);
        await model.CalculateRouteAsync(); Assert.NotNull(model.RouteResult);
        api.Calculate = (_, _) => throw new GeoApiException(GeoApiFailure.NoRoute);
        await model.CalculateRouteAsync();
        Assert.Null(model.RouteResult); Assert.Empty(model.RouteMetrics);
        Assert.Single(model.Pickups); Assert.Single(model.Deliveries);
        Assert.Contains("Không tìm thấy đường", model.RoutingMessage); Assert.False(model.IsRouting);
    }

    [Theory]
    [InlineData(GeoApiFailure.SessionExpired)] [InlineData(GeoApiFailure.Connection)]
    [InlineData(GeoApiFailure.Timeout)] [InlineData(GeoApiFailure.Provider)]
    public async Task AuthenticationAndRefreshFailuresKeepPreviousRouteAndPoints(GeoApiFailure failure)
    {
        var api = new Fake(); using var model = new MapTestViewModel(api); SetPoints(model);
        await model.CalculateRouteAsync(); var previous = model.RouteResult;
        api.Calculate = (_, _) => throw new GeoApiException(failure);
        await model.CalculateRouteAsync(); Assert.Same(previous, model.RouteResult);
        Assert.Single(model.Pickups); Assert.Single(model.Deliveries); Assert.False(model.IsRouting);
    }

    [Fact]
    public async Task LateOldErrorCannotEraseNewSuccessfulRoute()
    {
        var pending = new TaskCompletionSource<RouteResponse>();
        var api = new Fake { Calculate = (_,_) => pending.Task };
        using var model = new MapTestViewModel(api); SetPoints(model);
        var old = model.CalculateRouteAsync();
        model.ClearRoute(); api.Calculate = (_,_) => Task.FromResult(Route);
        await model.CalculateRouteAsync();
        pending.SetException(new GeoApiException(GeoApiFailure.Provider)); await old;
        Assert.Equal(Route.DistanceMeters, model.RouteResult!.DistanceMeters);
        Assert.Contains("Đã tính tuyến",model.RoutingMessage);
        Assert.False(model.IsRouting);
    }

    public static IEnumerable<object[]> InvalidRoutes()
    {
        yield return [Route with { DistanceMeters = double.NaN }];
        yield return [Route with { DurationSeconds = double.PositiveInfinity }];
        yield return [Route with { DistanceMeters = -1 }];
        yield return [Route with { DurationSeconds = -1 }];
        yield return [Route with { Geometry = null! }];
        yield return [Route with { Geometry = new("Polygon", [[106,10],[107,11]]) }];
        yield return [Route with { Geometry = new("LineString", [[106,10]]) }];
        yield return [Route with { Geometry = new("LineString", [[106,91],[107,11]]) }];
        yield return [Route with { Geometry = new("LineString", [[double.NaN,10],[107,11]]) }];
        yield return [Route with { Geometry = new("LineString", [null!,[107,11]]) }];
        yield return [Route with { Geometry = new("LineString", [[106,10,3],[107,11]]) }];
        yield return [Route with { ServiceAreaChecks = [] }];
        yield return [Route with { ServiceAreaChecks = [new(A.Coordinate,true,null,null),new(A.Coordinate,true,null,null)] }];
        yield return [Route with { ServiceAreaChecks = [null!,new(B.Coordinate,true,null,null)] }];
    }
    [Theory, MemberData(nameof(InvalidRoutes))]
    public void InvalidGeometryMetricsOrChecksRejected(RouteResponse route)
    {
        var error = Assert.Throws<GeoApiException>(() => GeoApiClient.ValidateRouteResponse(route, [A.Coordinate,B.Coordinate]));
        Assert.Equal(GeoApiFailure.InvalidResponse, error.Failure);
    }

    [Fact]
    public async Task BridgeHoldsLatestEndpointsAndRouteUntilReadyIncludingClear()
    {
        using var model = new MapTestViewModel(new Fake()); SetPoints(model);
        var bridge = new MapMarkerBridge(); var messages = new List<string>();
        await model.CalculateRouteAsync(); bridge.SetSnapshot(model.MapSnapshot);
        model.ClearRoute(); bridge.SetSnapshot(model.MapSnapshot);
        bridge.SetReady(messages.Add);
        using var doc = JsonDocument.Parse(messages[^1]);
        var state = doc.RootElement.GetProperty("state");
        Assert.Equal("snapshot", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("Geometry").ValueKind);
        Assert.Equal("L1", state.GetProperty("Points")[0].GetProperty("Label").GetString());
        Assert.Equal(A.DisplayName, state.GetProperty("Points")[0].GetProperty("Name").GetString());
        bridge.SetNotReady(); await model.CalculateRouteAsync(); bridge.SetSnapshot(model.MapSnapshot); bridge.SetReady(messages.Add);
        using var next = JsonDocument.Parse(messages[^1]);
        Assert.Equal(106.698, next.RootElement.GetProperty("state").GetProperty("Geometry").GetProperty("Coordinates")[0][0].GetDouble());
        Assert.DoesNotContain("token", messages[^1], StringComparison.OrdinalIgnoreCase);
    }
    private sealed class Fake : IGeoApiClient
    {
        public int Calls; public RouteRequest? Request; public CancellationToken Token;
        public Func<RouteRequest,CancellationToken,Task<RouteResponse>> Calculate = (_,_) => Task.FromResult(Route);
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest request,CancellationToken token)
        { Calls++; Request=request; Token=token; return Calculate(request,token); }
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request,CancellationToken token) => Task.FromResult(new GeocodeResponse([]));
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto point,CancellationToken token) => Task.FromResult(new ServiceAreaResponse(point,true,null,"2020"));
    }
}
