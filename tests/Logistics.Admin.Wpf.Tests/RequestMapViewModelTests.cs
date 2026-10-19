using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RequestMapViewModelTests
{
    private static RequestMapStop Stop(bool confirmed = false) => new(Guid.NewGuid(), 17, "PICKUP", 1,
        "Địa chỉ trên form", "10.123456", "106.123456", confirmed);
    private static RequestStopLocationRequest Input(params RequestMapStop[] stops) => new(stops, [], "context");
    private static RequestMapViewModel Model(FakeGeo geo, params RequestMapStop[] stops) => new(Input(stops), geo,
        (_, _) => Task.FromResult(new LocationSelectionOutcome(LocationSelectionStatus.Applied)));
    private static GeocodingCandidateDto Candidate(double lat = 10.7654325) => new("Tên provider", new() { Latitude = lat, Longitude = 106.1234565 }, null, null);

    [Fact] public async Task AutoSearchIsSuggestionOnly_AndConfirmedBaselineIsUntouched()
    {
        var saved = Stop(true); var draft = Stop(); var geo = new FakeGeo();
        using var model = Model(geo, saved, draft); model.Start(); await model.PendingSearch; await model.PendingArea;
        Assert.Equal(1, geo.SearchCalls); Assert.True(model.Points[0].IsConfirmed);
        Assert.Equal(10.123456m, model.Points[0].Latitude);
        Assert.Single(model.Points[1].Candidates); Assert.False(model.Points[1].IsConfirmed);
        Assert.Equal(draft.Address, model.Points[1].Address); Assert.Equal(10.123456m, model.Points[1].Latitude);
        Assert.False(model.CanApply); Assert.Equal(0, geo.RouteCalls);
        Assert.Equal(2, model.MapSnapshot.Points.Length); Assert.Null(model.MapSnapshot.Geometry);
        Assert.True(model.MapSnapshot.RequestMode);
    }

    [Fact] public async Task CandidateNormalizesBeforeAreaAndConfirmation_WithoutReplacingAddress()
    {
        var stop = Stop(); var geo = new FakeGeo(); using var model = Model(geo, stop);
        model.Start(); await model.PendingSearch;
        model.SelectCandidate(model.Points[0].Candidates.Single()); await model.PendingArea;
        var p = model.Points[0]; Assert.Equal(10.765433m, p.Latitude); Assert.Equal(106.123457m, p.Longitude);
        Assert.Equal(stop.Address, p.Address); Assert.False(p.IsConfirmed);
        Assert.Equal((double)p.Latitude!, geo.Checked.Last().Latitude);
        Assert.Equal((double)p.Longitude!, model.MapSnapshot.Points.Single().Longitude);
        p.Confirm(); Assert.True(model.CanApply);
        var selection = model.CaptureSelection().Stops.Single(); Assert.Equal(p.Latitude, selection.Latitude);
        p.Address += " sửa"; Assert.False(p.IsConfirmed); Assert.False(model.CanApply);
        Assert.Equal("Địa chỉ trên form", stop.Address);
    }

    [Fact] public async Task SingleFlightQueue_RejectsOldRevisionAndKeepsRowsSeparateWhenSelectionChanges()
    {
        var first = new TaskCompletionSource<GeocodeResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var geo = new FakeGeo { Search = (_, n, _) => n == 1 ? first.Task : Task.FromResult(new GeocodeResponse([Candidate()])) };
        using var model = Model(geo, Stop(), Stop()); model.Start();
        Assert.Equal(1, geo.SearchCalls);
        model.SelectedPoint = model.Points[1]; model.Points[0].Address = "Địa chỉ đã sửa";
        model.EnqueueSearch(model.Points[1], true); Assert.Equal(1, geo.SearchCalls);
        first.SetResult(new([Candidate(-10)])); await model.PendingSearch;
        Assert.Empty(model.Points[0].Candidates); Assert.Single(model.Points[1].Candidates);
        Assert.Equal(10.123456m, model.Points[1].Latitude); Assert.False(model.Points[1].IsConfirmed);
        Assert.Equal(1, geo.MaxConcurrent); Assert.Equal(2, geo.SearchCalls);
    }

    [Fact] public async Task PinAndDisposeRejectLateSearchAndAreaResponses()
    {
        var search = new TaskCompletionSource<GeocodeResponse>(); var area = new TaskCompletionSource<ServiceAreaResponse>();
        var geo = new FakeGeo { Search = (_,_,_) => search.Task, Area = (_,_) => area.Task };
        var model = Model(geo, Stop()); model.Start(); var pending = model.PendingSearch;
        model.PinCommand.Execute(null); model.Pick(new() { Latitude = 11.1, Longitude = 107.2 });
        Assert.Equal(11.1m, model.Points[0].Latitude); Assert.False(model.Points[0].IsConfirmed);
        model.Dispose(); search.SetResult(new([Candidate()]));
        area.SetResult(new(new() { Latitude = 10.123456, Longitude = 106.123456 }, true, null, "v"));
        await pending; await model.PendingArea;
        Assert.Empty(model.Points[0].Candidates); Assert.Null(model.Points[0].IsInServiceArea); Assert.False(model.CanApply);
    }

    [Theory] [InlineData(true)] [InlineData(false)] [InlineData(null)]
    public async Task AreaPolicyAndFullApply_UnknownCanRetry(bool? inside)
    {
        var geo = new FakeGeo { Inside = inside }; using var model = Model(geo, Stop(), Stop()); model.Start();
        await model.PendingArea; await model.PendingSearch;
        foreach (var p in model.Points) p.Confirm();
        Assert.Equal(inside.HasValue, model.CanApply);
        if (inside is null)
        {
            Assert.Throws<InvalidOperationException>(() => model.CaptureSelection()); geo.Inside = false;
            foreach (var p in model.Points) { await model.CheckAreaAsync(p); p.Confirm(); }
            Assert.True(model.CanApply);
        }
        if (inside == false) Assert.Contains("ngoài vùng", model.Points[0].AreaText);
        model.Points[1].Address += " sửa"; Assert.False(model.CanApply);
    }

    [Fact] public async Task FailedConfirmKeepsSessionEditsForRetry_AndPreventsConcurrentApply()
    {
        var geo = new FakeGeo(); using var model = Model(geo, Stop()); model.Start(); await model.PendingArea;
        model.Points[0].Confirm(); var pending = new TaskCompletionSource<LocationSelectionOutcome>(); var calls = 0;
        Task<LocationSelectionOutcome> Apply(RequestLocationsSelection _, CancellationToken __) { calls++; return pending.Task; }
        var first = model.ApplyAsync(Apply); await model.ApplyAsync(Apply);
        Assert.Equal(1, calls); Assert.False(model.CanEdit);
        pending.SetException(new TimeoutException()); await first;
        Assert.True(model.CanApply); Assert.True(model.Points[0].IsConfirmed); Assert.Null(model.Result);
        await model.ApplyAsync((_,_) => Task.FromResult(new LocationSelectionOutcome(LocationSelectionStatus.Applied)));
        Assert.NotNull(model.Result); Assert.Equal(0, geo.RouteCalls);
    }

    [Fact] public async Task DisposedSessionDoesNotPublishLateConfirm()
    {
        var geo = new FakeGeo(); using var model = Model(geo, Stop(true)); model.Start(); await model.PendingArea;
        var pending = new TaskCompletionSource<LocationSelectionOutcome>(); var published = false; model.Applied += () => published = true;
        var apply = model.ApplyAsync((_,_) => pending.Task); model.Dispose(); await apply;
        pending.SetResult(new(LocationSelectionStatus.Applied)); Assert.False(published); Assert.Null(model.Result);
    }

    [Fact] public async Task OldAreaResponseCannotAuthorizeNewCoordinate()
    {
        var pending = new TaskCompletionSource<ServiceAreaResponse>(); var geo = new FakeGeo { Area = (_,_) => pending.Task };
        using var model = Model(geo, Stop(true)); model.Start(); var old = model.PendingArea;
        geo.Area = null; geo.Inside = null; model.Points[0].SetCoordinate(12,108); await model.PendingArea;
        pending.SetResult(new(new() { Latitude = 10.123456, Longitude = 106.123456 }, true,null,"old")); await old;
        model.Points[0].Confirm(); Assert.Null(model.Points[0].IsInServiceArea); Assert.False(model.CanApply);
    }

    [Fact] public async Task SearchFailureKeepsAddressAndAllowsExplicitRetry()
    {
        var stop = Stop(); var geo = new FakeGeo { Search = (_,_,_) => throw new TimeoutException() };
        using var model = Model(geo, stop); model.Start(); await model.PendingSearch;
        Assert.Equal(stop.Address, model.Points[0].Address); Assert.Empty(model.Points[0].Candidates);
        Assert.Contains("thử lại", model.Points[0].Message); geo.Search = null;
        model.EnqueueSearch(model.Points[0],true); await model.PendingSearch;
        Assert.Single(model.Points[0].Candidates); Assert.False(model.Points[0].IsConfirmed);
    }

    [Fact] public async Task SessionThroughReceiptFlow_UsesSameCanonicalCoordinateForAreaMarkerHttpAndForm()
    {
        var form = new TransportRequestStopEditorItem { Address = "Địa chỉ trên form", SequenceNumber = 1 };
        var flow = new RequestLocationSelectionFlow(() => [form], () => []); var geo = new FakeGeo();
        Task<LocationSelectionOutcome> Apply(RequestLocationsSelection selection,CancellationToken token) =>
            flow.ConfirmAndApplyAsync(selection,(request,_) =>
            {
                Assert.Equal((decimal)geo.Checked.Last().Latitude!,request.Latitude);
                Assert.Equal(selection.Stops.Single().Latitude,request.Latitude);
                return Task.FromResult(new Logistics.Contracts.TransportRequests.RequestLocationConfirmationResponse("fixture-receipt",true));
            },token);
        using var model = new RequestMapViewModel(flow.Request,geo,Apply);
        model.Start(); await model.PendingSearch;
        Assert.Null(model.Points[0].Latitude); Assert.Empty(form.LatitudeText); Assert.False(model.CanApply);
        model.SelectCandidate(model.Points[0].Candidates.Single()); await model.PendingArea;
        model.Points[0].Confirm(); await model.ApplyAsync(Apply);
        Assert.NotNull(model.Result); Assert.Equal("10.765433",form.LatitudeText); Assert.Equal("106.123457",form.LongitudeText);
        Assert.Equal((double)model.Result.Stops.Single().Latitude,model.MapSnapshot.Points.Single().Latitude);
        Assert.Equal("fixture-receipt",form.LocationConfirmationToken); Assert.Equal(0,geo.RouteCalls);
    }

    [Fact] public void EmptyAndDuplicateInputsCannotApply()
    {
        using var model = Model(new()); Assert.False(model.CanApply);
        var stop = Stop(); Assert.Throws<ArgumentException>(() => Model(new(), stop, stop));
    }

    [Theory] [InlineData(10.1234565, 10.123457)] [InlineData(-10.1234565, -10.123457)]
    [InlineData(0.0000005, 0.000001)] [InlineData(-0.0000005, -0.000001)]
    [InlineData(-0.00000001, 0)] [InlineData(90, 90)] [InlineData(-90, -90)]
    public void PrecisionUsesRoundTripDecimalAndAwayFromZero(double input, double expected)
    {
        var result = RequestMapCoordinates.Normalize(input, 180);
        Assert.Equal((decimal)expected, result.Latitude); Assert.Equal(180m, result.Longitude);
        if (result.Latitude == 0) Assert.Equal(0, decimal.GetBits(result.Latitude)[3]);
    }
    [Theory] [InlineData(double.NaN, 0)] [InlineData(double.PositiveInfinity, 0)]
    [InlineData(90.00000001, 0)] [InlineData(-90.00000001, 0)] [InlineData(0, 180.00000001)]
    [InlineData(0, -180.00000001)] [InlineData(0, double.NegativeInfinity)]
    public void RejectsOriginalInvalidCoordinatesBeforeRounding(double lat, double lon) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RequestMapCoordinates.Normalize(lat, lon));

    private sealed class FakeGeo : IGeoApiClient
    {
        public Func<GeocodeRequest,int,CancellationToken,Task<GeocodeResponse>>? Search;
        public Func<CoordinateDto,CancellationToken,Task<ServiceAreaResponse>>? Area;
        public bool? Inside = true;
        public int SearchCalls, RouteCalls, MaxConcurrent; private int _active;
        public List<CoordinateDto> Checked { get; } = [];
        public async Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request, CancellationToken token)
        {
            var n = ++SearchCalls; MaxConcurrent = Math.Max(MaxConcurrent, ++_active);
            try { return await (Search?.Invoke(request,n,token) ?? Task.FromResult(new GeocodeResponse([Candidate()]))); }
            finally { _active--; }
        }
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto coordinate, CancellationToken token)
        { Checked.Add(coordinate); return Area?.Invoke(coordinate, token) ?? Task.FromResult(new ServiceAreaResponse(coordinate, Inside, null, "v")); }
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest request, CancellationToken token)
        { RouteCalls++; throw new InvalidOperationException("Request Map must not route"); }
    }
}
