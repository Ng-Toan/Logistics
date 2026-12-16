using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Maps;
using Logistics.Contracts.Geospatial;
using Logistics.Contracts.TransportRequests;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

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

public sealed class RequestMapReverseTests
{
    private sealed class Geo : IGeoApiClient, IReverseGeoApiClient
    {
        public Func<CoordinateDto,CancellationToken,Task<GeocodeResponse>> Reverse = (p,_) => Task.FromResult(new GeocodeResponse([new("Địa chỉ gợi ý mới",p,null,null)]));
        public int ReverseCalls, Active, MaxActive, RouteCalls;
        public List<CoordinateDto> ReverseCoordinates = [], AreaCoordinates = [];
        public async Task<GeocodeResponse> ReverseAsync(CoordinateDto point,CancellationToken token)
        {
            ReverseCalls++; ReverseCoordinates.Add(point); MaxActive=Math.Max(MaxActive,++Active);
            try { return await Reverse(point,token); } finally { Active--; }
        }
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request,CancellationToken token)=>Task.FromResult(new GeocodeResponse([]));
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto point,CancellationToken token)
        { AreaCoordinates.Add(point);return Task.FromResult(new ServiceAreaResponse(point,true,null,"fixture")); }
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest request,CancellationToken token)
        { RouteCalls++;throw new InvalidOperationException("Must not route"); }
    }
    private static TransportRequestStopEditorItem Row(int n=1)=>new(){Id=n,SequenceNumber=n,StopType=n<3?"PICKUP":"DELIVERY",Address="Cổng 7, kho 12, địa chỉ ban đầu",LatitudeText="10.1",LongitudeText="106.1"};
    private static void Pin(RequestMapViewModel model,double lat=10.7654325)
    { model.PinCommand.Execute(null);model.Pick(new(){Latitude=lat,Longitude=106.1234565}); }
    private static Task<LocationSelectionOutcome> NoApply(RequestLocationsSelection _,CancellationToken __)=>throw new InvalidOperationException();

    [Theory][InlineData(true)][InlineData(false)]
    public async Task PinDecisionThenConfirmationAndReceiptApplyOnlyTheIntendedPoint(bool use)
    {
        var rows=new[]{Row(),Row(2),Row(3)};var original=rows[0].Address;
        var links=new[]{new TransportRequestCargoEditorItem{CargoName="Gạo",PickupStopKey=rows[0].ClientKey,DeliveryStopKey=rows[2].ClientKey}};
        var flow=new RequestLocationSelectionFlow(()=>rows,()=>links);var geo=new Geo();
        Task<LocationSelectionOutcome> Apply(RequestLocationsSelection s,CancellationToken t)=>flow.ConfirmAndApplyAsync(s,(r,_)=>Task.FromResult(new RequestLocationConfirmationResponse("fixture",true)),t);
        using var model=new RequestMapViewModel(flow.Request,geo,Apply);model.Start();await model.PendingSearch;await model.PendingArea;
        Assert.Equal(0,geo.ReverseCalls);Pin(model);await model.PendingReverse;await model.PendingArea;
        var p=model.Points[0];Assert.Equal(original,p.Address);Assert.Equal(original,rows[0].Address);
        Assert.False(model.ConfirmPointCommand.CanExecute(null));p.Confirm();Assert.False(p.IsConfirmed);
        Assert.Equal(10.765433m,p.Latitude);Assert.Equal(geo.ReverseCoordinates.Single().Latitude,geo.AreaCoordinates.Last().Latitude);
        Assert.Equal(geo.ReverseCoordinates.Single().Longitude,model.MapSnapshot.Points[0].Longitude);
        (use?model.UsePinAddressCommand:model.KeepAddressCommand).Execute(null);await model.PendingArea;
        Assert.False(p.AddressDecisionRequired);Assert.Equal(use?"Địa chỉ gợi ý mới":original,p.Address);
        foreach(var point in model.Points)point.Confirm();await model.ApplyAsync(Apply);
        Assert.NotNull(model.Result);Assert.Equal(p.Address,rows[0].Address);Assert.Equal("10.765433",rows[0].LatitudeText);
        Assert.Equal(original,rows[1].Address);Assert.Equal("10.1",rows[1].LatitudeText);Assert.Equal(1,rows[0].Id);
        Assert.Equal(rows[0].ClientKey,links[0].PickupStopKey);Assert.Equal(0,geo.RouteCalls);
    }
    [Theory][InlineData(false,false)][InlineData(false,true)][InlineData(true,false)][InlineData(true,true)]
    public async Task FailureOrEmptyResultPermitsKeepOrManualAddress(bool empty,bool edit)
    {
        var row=Row();var flow=new RequestLocationSelectionFlow(()=>[row],()=>[]);var geo=new Geo{Reverse=(_,_)=>empty?Task.FromResult(new GeocodeResponse([])):throw new GeoApiException(GeoApiFailure.Timeout)};
        using var model=new RequestMapViewModel(flow.Request,geo,NoApply);Pin(model);await model.PendingReverse;
        var p=model.Points[0];Assert.True(p.AddressDecisionRequired);Assert.False(p.CanUsePinAddress);Assert.False(p.ReverseLoading);
        Assert.False(model.CanApply);Assert.False(model.ConfirmPointCommand.CanExecute(null));
        if(edit)p.Address="Cổng 8, địa chỉ sửa thủ công";else model.KeepAddressCommand.Execute(null);
        await model.PendingArea;p.Confirm();Assert.True(model.CanApply);Assert.Equal("10.1",row.LatitudeText);
        Assert.Equal("Cổng 7, kho 12, địa chỉ ban đầu",row.Address); // Cancel/dispose never applies.
    }
    [Fact]public async Task PinAToBSerializesReverseAndIgnoresAResponseEvenWhenProviderIgnoresCancellation()
    {
        var first=new TaskCompletionSource<GeocodeResponse>();var count=0;var geo=new Geo{Reverse=(p,_)=>++count==1?first.Task:Task.FromResult(new GeocodeResponse([new("Ghim B",p,null,null)]))};
        var flow=new RequestLocationSelectionFlow(()=>[Row()],()=>[]);using var model=new RequestMapViewModel(flow.Request,geo,NoApply);
        Pin(model,10.2);Pin(model,10.3);Assert.Equal(1,geo.ReverseCalls);
        first.SetResult(new([new("Ghim A",new(){Latitude=10.2,Longitude=106.123457},null,null)]));await model.PendingReverse;
        Assert.Equal("Ghim B",model.Points[0].PinAddress);Assert.Equal(10.3m,model.Points[0].Latitude);
        Assert.Equal(2,geo.ReverseCalls);Assert.Equal(1,geo.MaxActive);
    }
    [Theory][InlineData("edit")][InlineData("close")][InlineData("keep")][InlineData("select")]
    public async Task LateReverseCannotOverwriteManualChoiceOrLeakIntoOtherPoint(string operation)
    {
        var pending=new TaskCompletionSource<GeocodeResponse>();var geo=new Geo{Reverse=(_,_)=>pending.Task};
        var rows=new[]{Row(),Row(2)};var flow=new RequestLocationSelectionFlow(()=>rows,()=>[]);
        using var model=new RequestMapViewModel(flow.Request,geo,NoApply);Pin(model);var p=model.Points[0];
        if(operation=="edit")p.Address="Địa chỉ thủ công mới";
        if(operation=="close")model.Dispose();
        if(operation=="keep")model.KeepAddressCommand.Execute(null);
        if(operation=="select")model.SelectedPoint=model.Points[1];
        pending.SetResult(new([new("Kết quả muộn",new(){Latitude=1,Longitude=2},null,null)]));await model.PendingReverse;
        Assert.NotEqual("Kết quả muộn",p.Address);Assert.Empty(model.Points[1].PinAddress);
        if(operation!="select")Assert.Empty(p.PinAddress);
        Assert.Equal("Cổng 7, kho 12, địa chỉ ban đầu",rows[0].Address);
    }
    [Fact]public async Task SameCanonicalPinDoesNotInvalidateOrReverse()
    {
        var row=Row();row.SetLocationReceipt("existing");var flow=new RequestLocationSelectionFlow(()=>[row],()=>[]);var geo=new Geo();
        using var model=new RequestMapViewModel(flow.Request,geo,NoApply);model.Start();await model.PendingArea;
        model.PinCommand.Execute(null);model.Pick(new(){Latitude=10.10000001,Longitude=106.10000001});
        Assert.Equal(0,geo.ReverseCalls);Assert.True(model.Points[0].IsConfirmed);Assert.False(model.Points[0].AddressDecisionRequired);
    }
    [Fact]public async Task SecondReceiptFailureLeavesAllRowsUntouchedAndRetryKeepsDecision()
    {
        var rows=new[]{Row(),Row(2)};var flow=new RequestLocationSelectionFlow(()=>rows,()=>[]);var geo=new Geo();var calls=0;
        Task<LocationSelectionOutcome> Apply(RequestLocationsSelection s,CancellationToken t)=>flow.ConfirmAndApplyAsync(s,(r,_)=>++calls==2?throw new TimeoutException():Task.FromResult(new RequestLocationConfirmationResponse("fixture",true)),t);
        using var model=new RequestMapViewModel(flow.Request,geo,Apply);model.Start();await model.PendingArea;Pin(model);await model.PendingReverse;
        model.UsePinAddressCommand.Execute(null);await model.PendingArea;foreach(var p in model.Points)p.Confirm();
        await model.ApplyAsync(Apply);Assert.Null(model.Result);Assert.All(rows,r=>Assert.Equal("10.1",r.LatitudeText));
        Assert.Equal("Địa chỉ gợi ý mới",model.Points[0].Address);await model.ApplyAsync(Apply);Assert.NotNull(model.Result);
        Assert.Equal("Địa chỉ gợi ý mới",rows[0].Address);
    }
}

[CollectionDefinition("Request Map WPF window", DisableParallelization = true)]
public sealed class RequestMapWindowCollection;

[Collection("Request Map WPF window")]
public sealed class RequestMapWindowTests
{
    [Theory][InlineData(1000,620)][InlineData(1320,820)][InlineData(1800,1000)]
    public void ActualWindowBindsWholeRequestWithoutSelectedInput_AndApplyRequiresEveryPoint(double width,double height)
    {
        Exception? error = null;
        var stage = "starting STA";
        var thread = new Thread(() =>
        {
            try
            {
                var a = new RequestMapStop(Guid.NewGuid(),null,"PICKUP",1,"Địa chỉ lấy","10","106",true);
                var b = a with { ClientKey = Guid.NewGuid(), StopType = "DELIVERY", SequenceNumber = 2 };
                using var model = new RequestMapViewModel(new([a,b],[],"context"),new Geo(),
                    (_,_) => Task.FromResult(new LocationSelectionOutcome(LocationSelectionStatus.Applied)));
                stage = "constructing window";
                var window = new RequestMapWindow(model,new MapTileOptions("https://example.invalid/{z}/{x}/{y}.png",
                    "Logistics test", "Fixture", "https://example.invalid",19));
                try
                {
                    // Exercise compiled WPF markup and binding without showing a window or starting WebView2/network.
                    var root = (FrameworkElement)window.Content;
                    stage = "measuring markup";
                    root.Measure(new Size(width,height)); root.Arrange(new Rect(0,0,width,height)); root.UpdateLayout();
                    stage = "binding controls";
                    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.DataBind,new Action(() => { }));
                    var apply = Visuals<Button>(root).Single(b => Equals(b.Content,"Xác nhận và áp dụng"));
                    var stops = Visuals<ListBox>(root).Single(l => ReferenceEquals(l.ItemsSource,model.Points));
                    Assert.Equal(2,stops.Items.Count); Assert.Same(model.Points[0],stops.SelectedItem);
                    Assert.Same(model.ApplyCommand,apply.Command); Assert.False(apply.IsEnabled);
                    var bounds=apply.TransformToAncestor(root).TransformBounds(new Rect(apply.RenderSize));
                    Assert.True(bounds.Right<=root.ActualWidth && bounds.Bottom<=root.ActualHeight);
                    Assert.True(((FrameworkElement)window.FindName("BrowserContainer")).ActualWidth>=300);
                    model.Start(); Assert.True(model.CanApply);
                    model.Points[1].Address += " sửa";
                    Assert.False(apply.Command.CanExecute(null)); Assert.False(model.CanApply);
                    Assert.Equal(a.Address, model.Points[0].Input.Address);
                }
                finally { stage = "closing window"; window.Close(); }
            }
            catch (Exception e) { error = e; }
        });
        thread.IsBackground = true; thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)),"WPF binding test did not complete: " + stage);
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    private static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child = VisualTreeHelper.GetChild(parent,i);
            if(child is T match) yield return match;
            foreach(var descendant in Visuals<T>(child)) yield return descendant;
        }
    }
    private sealed class Geo : IGeoApiClient
    {
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request,CancellationToken token) => throw new Exception("Confirmed baseline must not search");
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto point,CancellationToken token) => Task.FromResult(new ServiceAreaResponse(point,true,null,"v"));
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest request,CancellationToken token) => throw new Exception("Request Map must not route");
    }
}
