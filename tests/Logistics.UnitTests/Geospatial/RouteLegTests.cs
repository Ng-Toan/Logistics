using System.Net;
using System.Text.Json.Nodes;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Geospatial;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Geospatial;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.UnitTests.Geospatial;

public class RouteLegTests
{
    private static readonly GeoCoordinate A = new(10.77, 106.69), B = new(10.78, 106.70);
    private static JsonObject Json() => JsonNode.Parse("""
        {"code":"Ok","routes":[{"distance":12.3,"duration":5.2,"legs":[{"distance":12.3,"duration":5.2},{"distance":0,"duration":0}],
        "geometry":{"type":"LineString","coordinates":[[106.69,10.77],[106.70,10.78]]}}]}
        """)!.AsObject();

    [Theory] [InlineData(2)] [InlineData(3)]
    public async Task ProviderUsesLegsFromOneRouteResponseIncludingZeroDuplicateVisit(int pointCount)
    {
        var json = Json(); if (pointCount == 2) json["routes"]![0]!["legs"]!.AsArray().RemoveAt(1);
        var handler = new Transport(json.ToJsonString()); using var http = new HttpClient(handler) { BaseAddress = new("http://test/") };
        var result = await new OsrmRoutingService(http).CalculateAsync(pointCount == 2 ? [A, B] : [A, B, B], default);
        Assert.Equal(1, handler.Calls); Assert.Equal(pointCount - 1, result.Legs!.Count);
        Assert.Equal(12.3, result.Legs[0].DistanceMeters); Assert.Equal(5.2, result.Legs[0].DurationSeconds);
        if (pointCount == 3) Assert.Equal(new RouteLegResult(0, 0), result.Legs[1]);
        Assert.Equal(result.DistanceMeters, result.Legs.Sum(l => l.DistanceMeters));
    }

    [Theory]
    [InlineData("missing")] [InlineData("short")] [InlineData("extra")] [InlineData("null")]
    [InlineData("negative-distance")] [InlineData("negative-duration")] [InlineData("string")]
    [InlineData("infinite-distance")] [InlineData("infinite-duration")]
    [InlineData("wrong-distance-total")] [InlineData("wrong-duration-total")]
    public async Task ProviderRejectsMalformedLegsAndTotals(string variant)
    {
        var json = Json(); var route = json["routes"]![0]!; var legs = route["legs"]!.AsArray();
        switch (variant)
        {
            case "missing": route.AsObject().Remove("legs"); break;
            case "short": legs.RemoveAt(1); break;
            case "extra": legs.Add(new JsonObject { ["distance"] = 0, ["duration"] = 0 }); break;
            case "null": legs[0] = null; break;
            case "negative-distance": legs[0]!["distance"] = -1; break;
            case "negative-duration": legs[0]!["duration"] = -1; break;
            case "string": legs[0]!["distance"] = "not a number"; break;
            case "infinite-distance": legs[0]!["distance"] = JsonNode.Parse("1e309"); break;
            case "infinite-duration": legs[0]!["duration"] = JsonNode.Parse("1e309"); break;
            case "wrong-distance-total": route["distance"] = 30; break;
            case "wrong-duration-total": route["duration"] = 30; break;
        }
        using var http = new HttpClient(new Transport(json.ToJsonString())) { BaseAddress = new("http://test/") };
        var error = await Assert.ThrowsAsync<GeoProviderException>(() => new OsrmRoutingService(http).CalculateAsync([A, B, B], default));
        Assert.Equal(GeoFailure.InvalidResponse, error.Failure);
    }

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
    public async Task ApplicationManualAndSuggestionKeepEachConfirmedRoutesOwnLegsWithoutPairCalls()
    {
        var fake = new Provider(); var stops = RouteSuggestionTests.Stops();
        var response = await new RouteSuggestionService(fake, fake, fake, new(), new()).SuggestAsync(new() { Stops = stops.ToList() }, default);
        Assert.True(response.IsImproved); Assert.Equal(2, fake.RouteCalls); Assert.Equal(1, fake.TableCalls);
        Assert.Equal(new[] { 10d, 20, 30 }, response.OriginalRoute.Legs!.Select(l => l.DistanceMeters));
        Assert.Equal(new[] { 1d, 2, 3 }, response.ProposedRoute.Legs!.Select(l => l.DistanceMeters));
        Assert.Equal(response.ProposedOrder, response.ProposedAreaChecks.Select(c => c.Id));
        fake.RouteCalls = 0;
        var manual = await new GeoApplicationService(fake, fake, fake).CalculateAsync(new() { Coordinates = stops.Select(p => p.Coordinate).ToList() }, default);
        Assert.Equal(1, fake.RouteCalls); Assert.Equal(response.OriginalRoute.Legs, manual.Legs);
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
    private sealed class Transport(string json) : HttpMessageHandler
    { public int Calls; protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { Calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }); } }
    private sealed class Provider : IRoutingService, IRouteCostMatrixService, IServiceAreaValidator, IGeocodingService
    {
        public int RouteCalls, TableCalls;
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken token)
        { var legs = ++RouteCalls == 1 ? new[] { new RouteLegResult(10, 20), new(20, 30), new(30, 40) } : [new(1, 15), new(2, 25), new(3, 35)]; return Task.FromResult(new RouteCalculationResult(legs.Sum(l => l.DistanceMeters), legs.Sum(l => l.DurationSeconds), points) { Legs = legs }); }
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken token)
        { TableCalls++; var m = RouteSuggestionTests.Matrix(4, 100); m.Durations[1][3] = m.Durations[3][2] = 1; return Task.FromResult(m); }
        public ServiceAreaResult Validate(GeoCoordinate p) => new(p, true, null, "2020");
        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string q, CancellationToken token) => throw new NotSupportedException();
    }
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
