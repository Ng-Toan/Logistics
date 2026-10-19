using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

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
