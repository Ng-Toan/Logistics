using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;
using System.Text.Json;

namespace Logistics.Admin.Wpf.Tests.Maps;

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

public sealed class MapRouteLegTests
{
    [Fact]
    public void ClientRejectsMissingExtraInvalidAndWrongOrdinalLegsAndHonorsRoundingTolerance()
    {
        var route = MapRoutingTests.Route; var points = new[] { MapTestViewModelTests.BenThanh.Coordinate, MapTestViewModelTests.DiAn.Coordinate };
        foreach (var legs in new IReadOnlyList<RouteLegDto>?[] { null, [], [new(0, 1, double.NaN, 0)], [new(0, 1, double.PositiveInfinity, 0)],
            [new(0, 1, -1, 0)], [new(0, 1, 0, -1)], [new(0, 1, 0, double.NaN)], [new(1, 0, route.DistanceMeters, route.DurationSeconds)],
            [new(0, 1, 0, 0)], [new(0, 1, route.DistanceMeters, route.DurationSeconds), new(1, 2, 0, 0)] })
            Assert.Throws<GeoApiException>(() => GeoApiClient.ValidateRouteResponse(route with { Legs = legs }, points));
        var tolerance = RouteLegValidation.SumTolerance(1);
        var accepted = new[] { new RouteLegDto(0, 1, route.DistanceMeters + tolerance - .0000001, route.DurationSeconds) };
        GeoApiClient.ValidateRouteResponse(route with { Legs = accepted }, points);
        Assert.Throws<GeoApiException>(() => GeoApiClient.ValidateRouteResponse(route with { Legs = [accepted[0] with { DistanceMeters = route.DistanceMeters + tolerance + .0000001 }] }, points));
        // Multiple independently rounded legs, including a 0 leg, are kept verbatim.
        var rounding = new[] { new RouteLegDto(0, 1, 1.1, 1.1), new RouteLegDto(1, 2, 1.1, 1.1), new RouteLegDto(2, 3, 0, 0) };
        Assert.True(RouteLegValidation.IsValid(2.1, 2.1, rounding, 4)); Assert.Equal(1.1, rounding[0].DistanceMeters);
    }

    [Fact]
    public async Task PresentationMatchesOccurrenceIdsRenameAndTemporaryFailureWithoutLosingLegs()
    {
        var fake = new Wpf(); using var vm = new MapTestViewModel(fake, fake);
        Add(vm, 0, MapPointKind.Pickup); Add(vm, 0, MapPointKind.Delivery); Add(vm, 1, MapPointKind.Delivery);
        await vm.CalculateRouteAsync(); Assert.Equal(2, vm.RouteLegRows.Count);
        Assert.NotEqual(vm.RouteLegRows[0].FromId, vm.RouteLegRows[0].ToId); Assert.Equal("0 km · 0 phút", vm.RouteLegRows[0].Metrics);
        var ids = vm.RouteLegRows.Select(r => (r.FromId, r.ToId)).ToArray(); var notifications = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.RouteLegRows)) notifications++; };
        vm.SelectedPoint = vm.Deliveries[0]; vm.EditName = "Tên mới rất dài để xem tooltip"; vm.RenameSelected();
        Assert.Equal("L1 → G1", vm.RouteLegRows[0].Endpoints); Assert.Contains("Đến: G1 · Tên mới", vm.RouteLegRows[0].Tooltip);
        Assert.Contains("Từ: L1 ·", vm.RouteLegRows[0].Tooltip); Assert.Equal(1, fake.RouteCalls); Assert.True(notifications > 0);
        fake.Failure = GeoApiFailure.SessionExpired; await vm.CalculateRouteAsync(); Assert.Equal(ids, vm.RouteLegRows.Select(r => (r.FromId, r.ToId)));
        vm.DeletePoint(vm.Deliveries[0].Id); Assert.Empty(vm.RouteLegRows);
    }

    [Fact]
    public async Task SuggestApplyDismissAndLateResponseKeepLegsWithCorrectOrder()
    {
        var fake = new Wpf(); using var vm = new MapTestViewModel(fake, fake);
        Add(vm, 0, MapPointKind.Pickup); Add(vm, 1, MapPointKind.Pickup); Add(vm, 2, MapPointKind.Delivery); Add(vm, 3, MapPointKind.Delivery);
        await vm.CalculateRouteAsync(); var original = vm.RouteLegRows.ToArray();
        await vm.SuggestRouteAsync(); vm.DismissSuggestion(); Assert.Equal(original, vm.RouteLegRows);
        await vm.SuggestRouteAsync(); vm.ApplySuggestion(); Assert.Equal(1, fake.RouteCalls);
        var order = vm.Points.Select(p => p.Id).ToArray(); Assert.Equal(order.Take(3), vm.RouteLegRows.Select(l => l.FromId)); Assert.Equal(order.Skip(1), vm.RouteLegRows.Select(l => l.ToId));
        Assert.Equal(vm.Points.Zip(vm.Points.Skip(1), (a,b) => $"{a.Label} → {b.Label}"), vm.RouteLegRows.Select(l => l.Endpoints));
        Assert.Equal(vm.Points.Zip(vm.Points.Skip(1), (a,b) => $"Từ: {a.Label} · {a.Name}\nĐến: {b.Label} · {b.Name}"), vm.RouteLegRows.Select(l => l.Tooltip));
        var pending = new TaskCompletionSource<RouteResponse>(TaskCreationOptions.RunContinuationsAsynchronously); fake.Pending = pending.Task;
        var old = vm.CalculateRouteAsync(); vm.ClearRoute(); fake.Pending = null; await vm.CalculateRouteAsync();
        var current = vm.RouteLegRows.ToArray(); pending.SetResult(Wpf.Route(new() { Coordinates = [new() { Latitude = 10.77, Longitude = 106.69 }, new() { Latitude = 10.78, Longitude = 106.70 }] })); await old;
        Assert.Equal(current, vm.RouteLegRows);
        vm.SelectedPoint = vm.Deliveries[1]; vm.MoveUpCommand.Execute(null); Assert.Empty(vm.RouteLegRows);
        await vm.CalculateRouteAsync(); Add(vm, 4, MapPointKind.Delivery); Assert.Empty(vm.RouteLegRows);
    }

    private static void Add(MapTestViewModel vm, int i, MapPointKind kind)
    { vm.SelectedResult = new($"Điểm {i}", new() { Latitude = 10.77 + i * .001, Longitude = 106.69 + i * .001 }, null, null); vm.AddPoint(kind); }

    private sealed class Wpf : IGeoApiClient, IGeoRouteSuggestionClient
    {
        public int RouteCalls; public GeoApiFailure? Failure; public Task<RouteResponse>? Pending;
        public static RouteResponse Route(RouteRequest r) => new(1200, 120, new("LineString", [[106.69, 10.77], [106.70, 10.78]]),
            r.Coordinates!.Select(p => new ServiceAreaResponse(p, true, null, "2020")).ToArray())
            { Legs = Enumerable.Range(0, r.Coordinates!.Count - 1).Select(i => new RouteLegDto(i, i + 1, i == r.Coordinates.Count - 2 ? 1200 : 0, i == r.Coordinates.Count - 2 ? 120 : 0)).ToArray() };
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r, CancellationToken token) { RouteCalls++; if (Failure is { } e) throw new GeoApiException(e); return Pending ?? Task.FromResult(Route(r)); }
        public async Task<RouteSuggestionResponse> SuggestAsync(RouteSuggestionRequest r, CancellationToken token)
        {
            if (r.Optimize) return MapSuggestionTests.Response(r);
            var route = await CalculateRouteAsync(new() { Coordinates = r.Stops!.Select(s => s.Coordinate).ToList() }, token);
            var ids = r.Stops!.Select(s => s.Id).ToArray();
            var checks = r.Stops!.Select((s, i) => new StopAreaCheckDto(s.Id, route.ServiceAreaChecks[i])).ToArray();
            return new(ids, ids, route, route, checks, checks, 0, 0, false, "FixedOrder", 50, "fixture");
        }
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto p, CancellationToken token) => Task.FromResult(new ServiceAreaResponse(p, true, null, "2020"));
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r, CancellationToken token) => throw new NotSupportedException();
    }
}

public class MapSuggestionTests
{
    [Fact]
    public async Task ConfiguredDepotLoadsOnEveryNewSessionAndSurvivesClearingEditableVisitsAndRoute()
    {
        var api = new Fake { Depot = new("CompanyDepot", "Chùa Vạn Đức", new() { Latitude = 10.8, Longitude = 106.7 }, "fixture", true) };
        using (var vm = new MapTestViewModel(api, api))
        {
            await vm.LoadCompanyDepotAsync(); await vm.LoadCompanyDepotAsync();
            Assert.Equal(1, api.DepotCalls); Assert.Equal("Kho", vm.MapSnapshot.Depot!.Label);
            Assert.Equal("Depot", vm.MapSnapshot.Depot.Kind); Assert.Empty(vm.Points);
            Add(vm, 0, MapPointKind.Pickup); vm.DeletePoint(vm.Points.Single().Id); vm.ClearRoute();
            Assert.NotNull(vm.MapSnapshot.Depot); Assert.Empty(vm.MapSnapshot.Points);
        }
        using var reopened = new MapTestViewModel(api, api);
        await reopened.LoadCompanyDepotAsync();
        Assert.Equal(2, api.DepotCalls); Assert.Equal(10.8, reopened.MapSnapshot.Depot!.Latitude);
        api.Depot = api.Depot with { Verified = false };
        using var unverified = new MapTestViewModel(api, api);
        await unverified.LoadCompanyDepotAsync();
        Assert.Null(unverified.MapSnapshot.Depot); Assert.Contains("chưa có vị trí", unverified.CollectionMessage);
    }

    private static void Add(MapTestViewModel vm, int i, MapPointKind kind)
    { vm.SelectedResult = new($"Điểm {i}", new() { Latitude = 10.77 + i * .001, Longitude = 106.69 + i * .001 }, null, null); vm.AddPoint(kind); }
    private static void Four(MapTestViewModel vm) { Add(vm, 0, MapPointKind.Pickup); Add(vm, 1, MapPointKind.Pickup); Add(vm, 2, MapPointKind.Delivery); Add(vm, 3, MapPointKind.Delivery); }
    internal static RouteSuggestionResponse Response(RouteSuggestionRequest request, bool improved = true)
    {
        var original = request.Stops!.ToArray(); var proposed = improved ? new[] { original[0], original[1], original[3], original[2] } : original;
        StopAreaCheckDto[] Checks(SuggestionStopDto[] plan) => plan.Select(p => new StopAreaCheckDto(p.Id, new(p.Coordinate, p.Kind == "Pickup" ? true : false, null, "2020"))).ToArray();
        RouteResponse Route(SuggestionStopDto[] plan, double meters, double seconds) => new(meters, seconds,
            new("LineString", plan.Select(p => new[] { p.Coordinate.Longitude!.Value, p.Coordinate.Latitude!.Value }).ToArray()), Checks(plan).Select(c => c.Check).ToArray())
            { Legs = TestRouteLegs.Dto(meters, seconds, plan.Length) };
        return new(original.Select(p => p.Id).ToArray(), proposed.Select(p => p.Id).ToArray(), Route(original, 1200, 100), Route(proposed, improved ? 800 : 1200, improved ? 80 : 100),
            Checks(original), Checks(proposed), improved ? -20 : 0, improved ? -400 : 0, improved, "DP", 50, "test");
    }

    [Fact]
    public async Task ComparisonKeepsCollectionAndMapUntilExplicitApplyWithoutAnotherRouteCall()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api, api); Four(vm); await vm.CalculateRouteAsync(); var oldRoute = vm.RouteResult;
        var original = vm.Points.ToArray(); var ids = original.Select(p => p.Id).ToArray(); var revision = vm.MapSnapshot.RouteRevision;
        await vm.SuggestRouteAsync(); Assert.True(vm.CanApplySuggestion); Assert.Equal(ids, vm.Points.Select(p => p.Id));
        Assert.Same(oldRoute, vm.RouteResult); Assert.Equal(revision, vm.MapSnapshot.RouteRevision); Assert.Equal(1, api.SuggestionCalls);
        Assert.Contains("1.2 km", vm.SuggestionComparison); Assert.Contains("-0.4 km", vm.SuggestionComparison);
        vm.SelectedPoint = original[2]; vm.EditName = "Tên mới"; vm.RenameSelected(); vm.OpenPoint(original[2].Id);
        Assert.NotNull(vm.Suggestion); vm.ApplySuggestion();
        Assert.Equal(new[] { ids[0], ids[1], ids[3], ids[2] }, vm.Points.Select(p => p.Id)); Assert.Equal("G2", original[2].Label); Assert.Equal("Tên mới", original[2].Name);
        Assert.All(original, p => Assert.Contains(p, vm.Points)); Assert.Equal(80, vm.RouteResult!.DurationSeconds);
        Assert.Equal(1, api.RouteCalls); Assert.Null(vm.Suggestion); Assert.Contains("2 điểm ngoài vùng", vm.RouteWarnings);
        Assert.True(vm.MapSnapshot.RouteRevision > revision);
    }

    [Fact]
    public async Task DismissAndProviderErrorKeepCurrentRouteAndNoImprovementCannotApply()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api, api); Four(vm); await vm.CalculateRouteAsync(); var old = vm.RouteResult;
        await vm.SuggestRouteAsync(); vm.DismissSuggestion(); Assert.Same(old, vm.RouteResult); Assert.Null(vm.Suggestion);
        api.Suggest = (r, _) => Task.FromResult(Response(r, false)); await vm.SuggestRouteAsync();
        Assert.False(vm.CanApplySuggestion); Assert.Contains("Chưa tìm", vm.SuggestionMessage); Assert.Same(old, vm.RouteResult);
        api.Suggest = (_, _) => throw new GeoApiException(GeoApiFailure.Timeout); await vm.SuggestRouteAsync();
        Assert.Null(vm.Suggestion); Assert.Same(old, vm.RouteResult); Assert.Contains("quá lâu", vm.SuggestionMessage);
    }

    [Theory]
    [InlineData("add", false)] [InlineData("delete", false)] [InlineData("reorder", false)] [InlineData("cancel", false)] [InlineData("close", false)]
    [InlineData("add", true)] [InlineData("reorder", true)] [InlineData("cancel", true)]
    public async Task MutationCancelCloseRejectsLateResponseOrError(string action, bool fail)
    {
        var pending = new TaskCompletionSource<RouteSuggestionResponse>(); var api = new Fake { Suggest = (_, _) => pending.Task };
        using var vm = new MapTestViewModel(api, api); Four(vm); await vm.CalculateRouteAsync(); var old = vm.RouteResult;
        var task = vm.SuggestRouteAsync(); var token = api.SuggestionToken; var request = api.Request!;
        await vm.SuggestRouteAsync(); Assert.Equal(1, api.SuggestionCalls);
        if (action == "add") Add(vm, 4, MapPointKind.Delivery);
        else if (action == "delete") vm.DeletePoint(vm.Deliveries[0].Id);
        else if (action == "reorder") { vm.SelectedPoint = vm.Deliveries[1]; vm.MoveUpCommand.Execute(null); }
        else if (action == "cancel") vm.DismissSuggestion(); else vm.Dispose();
        Assert.True(token.IsCancellationRequested);
        if (fail) pending.SetException(new GeoApiException(GeoApiFailure.Provider)); else pending.SetResult(Response(request));
        await task; Assert.Null(vm.Suggestion); Assert.Empty(vm.SuggestionMessage);
        if (action == "cancel") Assert.Same(old, vm.RouteResult);
    }

    [Fact]
    public async Task RenameAreaAndDraftDoNotInvalidatePendingSuggestionButTypeChangesDo()
    {
        var pending = new TaskCompletionSource<RouteSuggestionResponse>(); var api = new Fake { Suggest = (_, _) => pending.Task };
        using var vm = new MapTestViewModel(api, api); Four(vm); var task = vm.SuggestRouteAsync(); var request = api.Request!;
        vm.SelectedPoint = vm.Pickups[0]; vm.EditName = "Tên mới"; vm.RenameSelected(); await vm.RetryPointAreaAsync(vm.Pickups[0].Id);
        vm.MapPickEnabled = true; vm.SelectMapPoint(new() { Latitude = 10.8, Longitude = 106.8 }); vm.PreviewName = "Draft";
        pending.SetResult(Response(request)); await task; Assert.NotNull(vm.Suggestion);
        vm.Pickups[1].Kind = MapPointKind.Delivery; Assert.Null(vm.Suggestion);
    }

    [Fact]
    public async Task ApplyChecksSnapshotAgainAndRejectsUnexpectedResponsePermutationChecksAndMetrics()
    {
        var api = new Fake(); using var vm = new MapTestViewModel(api, api); Four(vm); await vm.SuggestRouteAsync();
        vm.Deliveries.Move(0, 1); vm.ApplySuggestion(); Assert.Null(vm.Suggestion); Assert.Null(vm.RouteResult);
        var stops = new List<SuggestionStopDto>
        {
            new(Guid.NewGuid(), "Pickup", new() { Latitude = 10.77, Longitude = 106.69 }),
            new(Guid.NewGuid(), "Pickup", new() { Latitude = 10.78, Longitude = 106.70 }),
            new(Guid.NewGuid(), "Delivery", new() { Latitude = 10.79, Longitude = 106.71 }),
            new(Guid.NewGuid(), "Delivery", new() { Latitude = 10.80, Longitude = 106.72 })
        };
        var request = new RouteSuggestionRequest { Stops = stops }; var valid = Response(request);
        foreach (var bad in new[] { valid with { ProposedOrder = valid.OriginalOrder.Reverse().ToArray() }, valid with { ProposedOrder = valid.ProposedOrder.Take(3).ToArray() },
            valid with { DurationDeltaSeconds = 999 }, valid with { IsImproved = false }, valid with { ProposedAreaChecks = valid.OriginalAreaChecks },
            valid with { ProposedRoute = valid.ProposedRoute with { DistanceMeters = double.NaN } } })
            Assert.Throws<GeoApiException>(() => GeoRouteSuggestionClient.Validate(bad, request.Stops));
        var origin = new RouteOriginDto("Fixture", "Synthetic depot", new() { Latitude = 10.76, Longitude = 106.68 }, "synthetic fixture", true);
        var originCheck = new ServiceAreaResponse(origin.Coordinate!, true, null, "2020");
        var withOriginRoute = new RouteResponse(1300, 110, new("LineString", [[106.68, 10.76], [106.69, 10.77], [106.70, 10.78], [106.71, 10.79], [106.72, 10.80]]),
            [originCheck, .. valid.OriginalRoute.ServiceAreaChecks]) { Legs = TestRouteLegs.Dto(1300, 110, 5) };
        var originResponse = valid with
        {
            OriginalRoute = withOriginRoute, ProposedRoute = withOriginRoute, DurationDeltaSeconds = 0, DistanceDeltaMeters = 0,
            IsImproved = false, ProposedOrder = valid.OriginalOrder, ProposedAreaChecks = valid.OriginalAreaChecks,
            Scope = "OriginAndServiceStops", Origin = origin,
            OriginalOriginLeg = new OriginLegDto(withOriginRoute.Legs[0].DistanceMeters, withOriginRoute.Legs[0].DurationSeconds),
            ProposedOriginLeg = new OriginLegDto(withOriginRoute.Legs[0].DistanceMeters, withOriginRoute.Legs[0].DurationSeconds)
        };
        GeoRouteSuggestionClient.Validate(originResponse, stops);
    }

    private sealed class Fake : IGeoApiClient, IGeoRouteSuggestionClient
    {
        public RouteOriginDto? Depot; public int DepotCalls;
        public Task<RouteOriginDto?> ReadCompanyDepotAsync(CancellationToken t) { DepotCalls++; return Task.FromResult(Depot); }
        public int RouteCalls, SuggestionCalls; public CancellationToken SuggestionToken; public RouteSuggestionRequest? Request;
        public Func<RouteSuggestionRequest, CancellationToken, Task<RouteSuggestionResponse>> Suggest = (r, _) => Task.FromResult(Response(r));
        public Task<RouteSuggestionResponse> SuggestAsync(RouteSuggestionRequest r, CancellationToken t)
        {
            if (!r.Optimize) { RouteCalls++; return Task.FromResult(Response(r, false)); }
            SuggestionCalls++; SuggestionToken = t; Request = r; return Suggest(r, t);
        }
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r, CancellationToken t)
        {
            RouteCalls++; return Task.FromResult(new RouteResponse(2500, 200, new("LineString", [[106.69, 10.77], [106.70, 10.78]]),
                r.Coordinates!.Select(p => new ServiceAreaResponse(p, true, null, "2020")).ToArray())
                { Legs = TestRouteLegs.Dto(2500, 200, r.Coordinates!.Count) });
        }
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r, CancellationToken t) => Task.FromResult(new GeocodeResponse([]));
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto p, CancellationToken t) => Task.FromResult(new ServiceAreaResponse(p, true, null, "2020"));
    }
}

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
