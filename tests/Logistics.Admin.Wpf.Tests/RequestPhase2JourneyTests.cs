using System.Net;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    private sealed class JourneyGeo : IGeoApiClient,IReverseGeoApiClient
    {
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r,CancellationToken t)=>Task.FromResult(new GeocodeResponse([]));
        public Task<GeocodeResponse> ReverseAsync(CoordinateDto p,CancellationToken t)=>Task.FromResult(new GeocodeResponse([new("Kho mới tại ghim, cổng 8, đường tổng hợp",new(){Latitude=11,Longitude=107},null,null)]));
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto p,CancellationToken t)=>Task.FromResult(new ServiceAreaResponse(p,true,null,"fixture"));
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r,CancellationToken t)=>throw new InvalidOperationException("Must not route");
    }
    [Fact]public void MapSaveReopenMovePinSaveSubmit_WithSampleLotsAndTwoEditorConflict_Fixture()=>OnSta(()=>
    {
        // DTO-backed server fixture, not PostgreSQL. Real editor, map session and receipt-application code.
        TransportRequestDetailResponse? stored=null;var events=new List<string>();var version=0L;
        TransportRequestDetailResponse Persist(TransportRequestDraftInput input)
        {
            var result=Reply(input);version++;
            stored=result with {Request=result.Request with {RowVersion=version,TotalWeightKg=750,TotalVolumeM3=3},
                Stops=result.Stops.OrderBy(s=>s.SequenceNumber).ToArray(),CargoLots=result.CargoLots.OrderBy(l=>l.Id).ToArray()};
            return stored;
        }
        var requests=new Requests
        {
            CreateResponse=i=>{events.Add("POST draft");return Task.FromResult(Persist(i));},
            DetailResponse=_=>Task.FromResult(stored!),
            UpdateResponse=(_,i)=>
            {
                events.Add("PUT draft");
                if(i.RowVersion!=stored!.Request.RowVersion)throw new AuthenticationApiException("Yêu cầu đã thay đổi",HttpStatusCode.Conflict);
                Assert.Equal(stored.Stops.Select(s=>s.Id),i.Stops.Select(s=>s.Id!.Value));
                return Task.FromResult(Persist(i));
            },
            SubmitResponse=(_,i)=>
            {
                events.Add("POST submit");Assert.Equal(stored!.Request.RowVersion,i.RowVersion);
                stored=stored with {Request=stored.Request with {Status="PendingReview",RowVersion=++version}};return Task.FromResult(stored);
            }
        };
        var vm=Editor(requests);Fill(vm);vm.AddPickupCommand.Execute(null);var second=vm.Stops[1];
        second.HandlingProvider="CUSTOMER";second.ContactName="Kho B";second.ContactPhone="0901234567";second.Address="Địa chỉ dài kho B, cổng tiếp nhận số 5, đường tổng hợp";
        second.LatitudeText="10.2";second.LongitudeText="106.2";
        var rice=vm.CargoLots[0];var fruit=vm.CargoLots[1];rice.CargoName="Gạo";rice.QuantityText="10";rice.Unit="bao";rice.WeightKgText="250";rice.VolumeM3Text="0.5";
        fruit.CargoName="Trái cây";fruit.QuantityText="50";fruit.Unit="thùng";fruit.WeightKgText="500";fruit.VolumeM3Text="2.5";fruit.PickupStopKey=second.ClientKey;
        vm.RequestedPickupText="2030-10-20 08:00";vm.RequestedDeliveryText="2030-10-20 18:00";
        vm.Stops[0].Note="Ghi chú dài: gọi trước khi tới cổng, giữ nguyên số kho và thông tin liên hệ.";
        vm.Stops[0].WindowStartText="2030-10-20 08:00";vm.Stops[0].WindowEndText="2030-10-20 10:00";
        rice.HandlingNote="Giữ khô ráo";fruit.HandlingNote="Tránh đè nặng";
        void Map(TransportRequestEditorViewModel editor,bool reverse)
        {
            var before=editor.Stops.Select(s=>s.Id).ToArray();var flow=new RequestLocationSelectionFlow(()=>editor.Stops,()=>editor.CargoLots);
            Assert.Equal(3,flow.Request.Stops.Count);Assert.Equal(2,flow.Request.CargoLinks.Count);
            Task<LocationSelectionOutcome> Apply(RequestLocationsSelection s,CancellationToken t)=>flow.ConfirmAndApplyAsync(s,(r,_)=>Task.FromResult(new RequestLocationConfirmationResponse("fixture",true)),t);
            using var map=new RequestMapViewModel(flow.Request,new JourneyGeo(),Apply);map.Start();
            if(reverse)
            {
                map.PinCommand.Execute(null);map.Pick(new(){Latitude=10.7654325,Longitude=106.1234565});
                Assert.True(map.Points[0].AddressDecisionRequired);map.UsePinAddressCommand.Execute(null);
            }
            foreach(var p in map.Points)p.Confirm();map.ApplyAsync(Apply).GetAwaiter().GetResult();Assert.NotNull(map.Result);
            Assert.Equal(before,editor.Stops.Select(s=>s.Id));
        }
        Map(vm,false);vm.SaveCommand.Execute(null);Assert.NotNull(stored);Assert.NotNull(vm.SavedResult);
        var baseline=stored!;Assert.Equal(750,stored!.Request.TotalWeightKg);Assert.Equal(3,stored.Request.TotalVolumeM3);
        var reopened=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());reopened.InitializeAsync(1).GetAwaiter().GetResult();
        var stale=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());stale.InitializeAsync(1).GetAwaiter().GetResult();
        Assert.Equal(vm.Stops[0].Note,reopened.Stops[0].Note);Assert.Empty(reopened.Stops[0].WindowEndText);
        Map(reopened,true);Assert.Equal("10.765433",reopened.Stops[0].LatitudeText);Assert.Equal("106.123457",reopened.Stops[0].LongitudeText);
        reopened.SaveCommand.Execute(null);Assert.True(stored!.Request.RowVersion>baseline.Request.RowVersion);
        Assert.Equal("Kho mới tại ghim, cổng 8, đường tổng hợp",stored.Stops[0].Address);Assert.NotNull(stored.Stops[0].LocationConfirmedAt);
        stale.Stops[0].Note="Nội dung của phiên thứ hai";stale.SaveCommand.Execute(null);
        Assert.True(stale.HasUnsavedChanges);Assert.Contains("Dữ liệu đang nhập vẫn được giữ",stale.StatusMessage);Assert.Equal("Nội dung của phiên thứ hai",stale.Stops[0].Note);
        Assert.NotEqual(stale.Stops[0].Note,stored.Stops[0].Note);
        // Save closes a real editor; sending must reopen rather than reuse its completed VM.
        var sender=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());sender.InitializeAsync(1).GetAwaiter().GetResult();
        sender.SubmitCommand.Execute(null);Assert.Equal("PendingReview",stored.Request.Status);
        Assert.Equal(new[]{"PUT draft","POST submit"},events.TakeLast(2));
        Assert.Equal(baseline.Stops.Select(s=>s.Id),stored.Stops.Select(s=>s.Id));Assert.Equal(baseline.CargoLots.Select(l=>l.Id),stored.CargoLots.Select(l=>l.Id));
        Assert.Equal(baseline.CargoLots.Select(l=>(l.PickupStopId,l.DeliveryStopId,l.Quantity,l.WeightKg,l.VolumeM3,l.HandlingNote)),stored.CargoLots.Select(l=>(l.PickupStopId,l.DeliveryStopId,l.Quantity,l.WeightKg,l.VolumeM3,l.HandlingNote)));
        Assert.Equal(baseline.RequestedPickupAt,stored.RequestedPickupAt);Assert.Equal(baseline.Stops[0].Note,stored.Stops[0].Note);
        var pending=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());pending.InitializeAsync(1).GetAwaiter().GetResult();Assert.False(pending.CanEdit);
    });
}
