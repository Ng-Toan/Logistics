using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;

namespace Logistics.UnitTests.Geospatial;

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
        var request = new RouteSuggestionRequest { Stops = RouteSuggestionTests.Stops().ToList() }; var valid = Response(request);
        foreach (var bad in new[] { valid with { ProposedOrder = valid.OriginalOrder.Reverse().ToArray() }, valid with { ProposedOrder = valid.ProposedOrder.Take(3).ToArray() },
            valid with { DurationDeltaSeconds = 999 }, valid with { IsImproved = false }, valid with { ProposedAreaChecks = valid.OriginalAreaChecks },
            valid with { ProposedRoute = valid.ProposedRoute with { DistanceMeters = double.NaN } } })
            Assert.Throws<GeoApiException>(() => GeoRouteSuggestionClient.Validate(bad, request.Stops));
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
